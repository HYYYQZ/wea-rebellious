using System;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;

namespace Wea.Core {
 // Plans an isolated child environment only. No shared ADB lifecycle operation.
 public static class ScrcpyApplicationLauncher {
  public static ProcessStartInfo CreateStartInfo(string executable, string adbExecutable, ScrcpyLaunchPlan plan) {
   if(plan==null) throw new ArgumentNullException("plan");
   var start=CreateBaseStartInfo(executable,adbExecutable);
   foreach(string argument in plan.Arguments) start.ArgumentList.Add(argument);
   return start;
  }
  internal const string PatchedInputVersion="5.0.1-wea-input-r1";
  internal const string PatchedLgplInputVersion="5.0.1-wea-input-lgpl-r1";

  internal static ProcessStartInfo CreateGuiAppStartInfo(string executable,string adbExecutable,ScrcpyLaunchPlan plan,bool patchedInput,bool forwardAudio=false) {
   var start=CreateStartInfo(executable,adbExecutable,plan);
   start.ArgumentList.Add("--no-audio"); // Device audio uses a separate, explicitly owned process.
   // Ordinary windows never observe or synchronize the Windows/Android
   // clipboard automatically. Direct typing uses Android's physical keyboard.
   // Local Draft remains a separate, explicit session paste path.
   start.ArgumentList.Add("--no-clipboard-autosync");
   if(patchedInput) {
    start.ArgumentList.Add("--keyboard=uhid");
    start.ArgumentList.Add("--mouse=sdk");
    start.ArgumentList.Add("--display-ime-policy=local"); // keep Android IME on the virtual display
   }
   return start;
  }

  static bool IsPatchedInputManifest(string verifiedManifest) {
   using var doc=System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(verifiedManifest));
   return doc.RootElement.TryGetProperty("version",out var version) &&
    (String.Equals(version.GetString(),PatchedInputVersion,StringComparison.Ordinal) ||
     String.Equals(version.GetString(),PatchedLgplInputVersion,StringComparison.Ordinal));
  }

  static ProcessStartInfo CreateBaseStartInfo(string executable, string adbExecutable) {
   ValidateExecutable(executable, "scrcpy");
   ValidateExecutable(adbExecutable, "ADB");
   var start=new ProcessStartInfo { FileName=executable, UseShellExecute=false, CreateNoWindow=true, WorkingDirectory=Path.GetDirectoryName(executable) };
   // scrcpy selects its ADB executable via the process-local ADB variable. Do
   // not inherit an unrelated server socket/port, or change global environment.
   start.Environment["ADB"]=adbExecutable;
   start.Environment.Remove("WEA_DRAFT_PIPE");
   // Do not inherit a caller-provided override for the already verified
   // client-matched Android server binary.
   start.Environment["SCRCPY_SERVER_PATH"]=Path.Combine(Path.GetDirectoryName(executable),"scrcpy-server");
   start.Environment.Remove("ADB_SERVER_SOCKET");
   start.Environment["ANDROID_ADB_SERVER_ADDRESS"]="127.0.0.1";
   start.Environment["ANDROID_ADB_SERVER_PORT"]="5037";
   return start;
  }
  static void ValidateExecutable(string path, string name) {
   if(String.IsNullOrWhiteSpace(path)) throw new ArgumentException(name+" executable is required");
   if(!Path.IsPathFullyQualified(path)) throw new ArgumentException(name+" path must be fully qualified; PATH lookup is disabled");
   if(!File.Exists(path)) throw new FileNotFoundException(name+" executable was not found at the configured path", path);
  }
  // Read-only ADB smart-socket host:version request. Never launches adb or changes server state.
  public static string QueryHostVersion(string address, int port, int timeoutMilliseconds) {
   if(address!="127.0.0.1" || port<1 || port>65535) throw new ArgumentException("Only loopback ADB endpoints are allowed");
   if(timeoutMilliseconds<100 || timeoutMilliseconds>5000) throw new ArgumentOutOfRangeException("timeoutMilliseconds");
   using(var client=new TcpClient()) {
    var connect=client.ConnectAsync(System.Net.IPAddress.Loopback,port);
    if(!connect.Wait(timeoutMilliseconds)) { client.Close(); throw new TimeoutException("ADB host version query timed out"); }
    try { connect.GetAwaiter().GetResult(); } catch { client.Close(); throw; }
    client.ReceiveTimeout=timeoutMilliseconds; client.SendTimeout=timeoutMilliseconds; var stream=client.GetStream();
    byte[] request=Encoding.ASCII.GetBytes("000Chost:version"); stream.Write(request,0,request.Length);
    byte[] status=ReadExact(stream,4); if(Encoding.ASCII.GetString(status)!="OKAY") throw new InvalidDataException("ADB host rejected version query");
    byte[] length=ReadExact(stream,4); int size; if(!Int32.TryParse(Encoding.ASCII.GetString(length),System.Globalization.NumberStyles.HexNumber,System.Globalization.CultureInfo.InvariantCulture,out size)||size<1||size>16) throw new InvalidDataException("Invalid ADB host version frame");
    string value=Encoding.ASCII.GetString(ReadExact(stream,size)); int parsed; if(value.Length!=4||!Int32.TryParse(value,System.Globalization.NumberStyles.HexNumber,System.Globalization.CultureInfo.InvariantCulture,out parsed)) throw new InvalidDataException("Malformed ADB host version"); return value;
   }
  }
  static byte[] ReadExact(Stream stream,int count) { var b=new byte[count]; int offset=0; while(offset<count) { int n=stream.Read(b,offset,count-offset); if(n==0) throw new EndOfStreamException("Truncated ADB host response"); offset+=n; } return b; }
  // The manifest is an explicitly selected test baseline, not an authenticity
  // signature. Protect its provenance separately before any real deployment.
  public static bool VerifyScrcpyPackage(string directory, string manifestPath) =>
   VerifyScrcpyPackageCore(directory,manifestPath,"scrcpy",false);
  internal const string MirrorWindowTitle="Phone-Desktop";
  public static ProcessStartInfo CreateMirrorStartInfo(string executable,string adbExecutable,string transport,bool nativeClipboard=false,bool forwardAudio=false) {
   if(String.IsNullOrWhiteSpace(transport) || !System.Text.RegularExpressions.Regex.IsMatch(transport,@"\A[A-Za-z0-9][A-Za-z0-9._:%\-\[\]]{0,254}\z"))
    throw new ArgumentException("An explicitly selected ADB transport is required.");
   var start=CreateBaseStartInfo(executable,adbExecutable);
   foreach(var argument in new[] {"--serial",transport,"--display-id=0","--keyboard=uhid","--mouse=sdk","--window-title="+MirrorWindowTitle})
    start.ArgumentList.Add(argument);
   start.ArgumentList.Insert(start.ArgumentList.Count-1,"--no-audio");
   if(!nativeClipboard) start.ArgumentList.Insert(start.ArgumentList.Count-1,"--no-clipboard-autosync");
   return start;
  }
  public static Process StartConfirmedMirror(string executable,string adbExecutable,string transport,string scrcpyManifest,string adbManifest,Func<bool> canStart,string draftPipe=null,bool nativeClipboard=false,bool forwardAudio=false) {
   if(canStart==null||!canStart())throw new InvalidOperationException("Mirror requires an explicit click for the confirmed device.");
   return StartCheckedRuntime(executable,adbExecutable,transport,false,scrcpyManifest,adbManifest,canStart,
    ()=>WithLocalDraft(CreateMirrorStartInfo(executable,adbExecutable,transport,nativeClipboard && DeclaresNativeTextClipboard(scrcpyManifest),forwardAudio),scrcpyManifest,draftPipe));
  }
  internal static ProcessStartInfo CreateDeviceAudioStartInfo(string executable,string adbExecutable,string transport) {
   if(String.IsNullOrWhiteSpace(transport)||!System.Text.RegularExpressions.Regex.IsMatch(transport,@"\A[A-Za-z0-9][A-Za-z0-9._:%\-\[\]]{0,254}\z"))
    throw new ArgumentException("An explicitly selected ADB transport is required.");
   var start=CreateBaseStartInfo(executable,adbExecutable);
   foreach(var argument in new[] {"--serial",transport,"--no-window","--no-video","--no-control",
       "--audio-source=output","--require-audio","--no-clipboard-autosync"})
    start.ArgumentList.Add(argument);
   return start;
  }
  internal static Process StartConfirmedDeviceAudio(string executable,string adbExecutable,string transport,
      string scrcpyManifest,string adbManifest,Func<bool> authorize) {
   if(authorize==null||!authorize())throw new InvalidOperationException("Device audio requires a current authorized target.");
   return StartCheckedRuntime(executable,adbExecutable,transport,false,scrcpyManifest,adbManifest,authorize,
    ()=>CreateDeviceAudioStartInfo(executable,adbExecutable,transport));
  }
  internal static ProcessStartInfo CreateScreenOffStartInfo(string executable,string adbExecutable,string transport) {
   if(String.IsNullOrWhiteSpace(transport)||!System.Text.RegularExpressions.Regex.IsMatch(transport,@"\A[A-Za-z0-9][A-Za-z0-9._:%\-\[\]]{0,254}\z"))
    throw new ArgumentException("An explicitly selected ADB transport is required.");
   var start=CreateBaseStartInfo(executable,adbExecutable);
   foreach(var argument in new[] {"--serial",transport,"--display-id=0","--no-window","--no-video","--no-audio",
       "--no-clipboard-autosync","--turn-screen-off","--keep-active"})
    start.ArgumentList.Add(argument);
   return start;
  }
  internal static Process StartConfirmedScreenOff(string executable,string adbExecutable,string transport,
      string scrcpyManifest,string adbManifest,Func<bool> authorize) {
   if(authorize==null||!authorize())throw new InvalidOperationException("Screen-off requires a current authorized target.");
   return StartCheckedRuntime(executable,adbExecutable,transport,false,scrcpyManifest,adbManifest,authorize,
    ()=>CreateScreenOffStartInfo(executable,adbExecutable,transport));
  }
  // Only an explicit shortcut click may use this entry; the ordinary CLI stays closed.
  public static Process StartConfirmedShortcut(string executable,string adbExecutable,LaunchCommand command,string scrcpyManifest,string adbManifest,Func<bool> canStart,Action<string> observeOutput=null,string draftPipe=null) {
   if(command==null||command.ImeMode||canStart==null||!canStart()) throw new InvalidOperationException("Shortcut launch was not explicitly authorized for the confirmed device.");
   return StartChecked(executable,adbExecutable,command,scrcpyManifest,adbManifest,canStart,observeOutput,guiApp:true,draftPipe:draftPipe);
  }
  // Notification-only entry requires the caller to revalidate consent, device and expiry.
  public static Process StartConfirmedNotification(string executable,string adbExecutable,LaunchCommand command,string scrcpyManifest,string adbManifest,Func<bool> canStart) {
   if(command==null||command.ImeMode||canStart==null||!canStart()) throw new InvalidOperationException("Notification launch was not explicitly authorized for the confirmed device.");
   return StartChecked(executable,adbExecutable,command,scrcpyManifest,adbManifest,canStart,guiApp:true);
  }
#if WEA_Z2R_TEST
  // Only the fixed, hash-listed IME experiment opts out of USB HID packaging.
  public static bool VerifyImeTestPackage(string directory, string manifestPath) =>
   VerifyScrcpyPackageCore(directory,manifestPath,"scrcpy-ime-z2r-test",true);
#endif
  static bool VerifyScrcpyPackageCore(string directory, string manifestPath, string expectedComponent, bool imeTest) {
#if !WEA_Z2R_TEST
   if(imeTest) return false;
#endif
   if(String.IsNullOrWhiteSpace(directory)||!Path.IsPathFullyQualified(directory)||!Directory.Exists(directory)||String.IsNullOrWhiteSpace(manifestPath)||!Path.IsPathFullyQualified(manifestPath)) return false;
   try {
    var manifestInfo=new FileInfo(manifestPath); if(!manifestInfo.Exists||manifestInfo.Length>65536||(manifestInfo.Attributes&FileAttributes.ReparsePoint)!=0) return false;
    using var manifest=System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(manifestPath));
    var document=manifest.RootElement;
    if(document.ValueKind!=System.Text.Json.JsonValueKind.Object||!document.TryGetProperty("schemaVersion",out var schema)||schema.GetInt32()!=1||!document.TryGetProperty("component",out var component)||component.GetString()!=expectedComponent||!document.TryGetProperty("version",out var version)||String.IsNullOrWhiteSpace(version.GetString())||!document.TryGetProperty("source",out var source)||!Uri.TryCreate(source.GetString(),UriKind.Absolute,out var sourceUri)||sourceUri.Scheme!=Uri.UriSchemeHttps||!document.TryGetProperty("files",out var files)||files.ValueKind!=System.Text.Json.JsonValueKind.Object) return false;
    if(imeTest) {
     if(!document.TryGetProperty("usbHid",out var usbHid)||usbHid.ValueKind!=System.Text.Json.JsonValueKind.False) return false;
    } else if(document.TryGetProperty("usbHid",out var usbHid)&&usbHid.ValueKind!=System.Text.Json.JsonValueKind.True) return false;
    var fields=new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal); foreach(var field in document.EnumerateObject()) if(!fields.Add(field.Name)) return false;
    string root=Path.GetFullPath(directory); if((File.GetAttributes(root)&FileAttributes.ReparsePoint)!=0) return false;
    var names=new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach(var item in files.EnumerateObject()) {
     if(!names.Add(item.Name)||item.Value.ValueKind!=System.Text.Json.JsonValueKind.String) return false;
     string expected=item.Value.GetString(); if(expected==null||expected.Length!=64||!System.Text.RegularExpressions.Regex.IsMatch(expected,"\\A[0-9a-f]{64}\\z",System.Text.RegularExpressions.RegexOptions.CultureInvariant)) return false;
     string path=Path.GetFullPath(Path.Combine(root,item.Name));
     if(!String.Equals(Path.GetDirectoryName(path),root,StringComparison.OrdinalIgnoreCase)||!String.Equals(Path.GetFileName(path),item.Name,StringComparison.OrdinalIgnoreCase)||!File.Exists(path)||(File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0) return false;
     using(var sha=System.Security.Cryptography.SHA256.Create()) using(var stream=File.OpenRead(path)) {
      string hash=BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","").ToLowerInvariant(); if(!String.Equals(hash,expected,StringComparison.Ordinal)) return false;
     }
    }
    if(imeTest) {
     var actualNames=new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
     foreach(string path in Directory.EnumerateFileSystemEntries(root)) {
      var attributes=File.GetAttributes(path);
      if((attributes&FileAttributes.Directory)!=0||(attributes&FileAttributes.ReparsePoint)!=0||!actualNames.Add(Path.GetFileName(path))) return false;
     }
     if(!actualNames.SetEquals(names)) return false;
    }
    bool HasDllPrefix(string prefix) { foreach(var name in names) if(name.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)&&name.EndsWith(".dll",StringComparison.OrdinalIgnoreCase)) return true; return false; }
    return (imeTest?names.Count==111:names.Count>=8)&&names.Contains("scrcpy.exe")&&names.Contains("scrcpy-server")&&names.Contains("SDL3.dll")&&(imeTest?!names.Contains("libusb-1.0.dll"):names.Contains("libusb-1.0.dll"))&&HasDllPrefix("avcodec-")&&HasDllPrefix("avformat-")&&HasDllPrefix("avutil-")&&HasDllPrefix("swresample-");
   } catch(Exception ex) when(ex is IOException||ex is UnauthorizedAccessException||ex is ArgumentException||ex is System.Security.SecurityException||ex is System.Text.Json.JsonException||ex is InvalidOperationException||ex is FormatException) { return false; }
  }
  public static bool ValidateLaunchPreconditions(string clientVersion, string hostVersion, string expectedVersion, System.Collections.Generic.IList<AdbDevice> devices, string transport, string scrcpyExecutable, string adbExecutable, string serverJar, string manifestPath, bool imeTest=false) {
   int c,h,e; if(!ParseVersion(clientVersion,out c)||!ParseVersion(hostVersion,out h)||!ParseVersion(expectedVersion,out e)||c!=h||c!=e) return false;
   if(devices==null||String.IsNullOrEmpty(transport)) return false; int matches=0; bool online=false; foreach(var d in devices) if(d!=null&&d.Transport==transport) { matches++; online=d.State=="device"; } if(matches!=1||!online) return false;
   try { ValidateExecutable(scrcpyExecutable,"scrcpy"); ValidateExecutable(adbExecutable,"ADB"); ValidateExecutable(serverJar,"scrcpy-server"); } catch(Exception ex) when(ex is ArgumentException||ex is IOException) { return false; }
   string packageDirectory=Path.GetDirectoryName(scrcpyExecutable);
#if WEA_Z2R_TEST
   bool packageVerified=imeTest?VerifyImeTestPackage(packageDirectory,manifestPath):VerifyScrcpyPackage(packageDirectory,manifestPath);
#else
   if(imeTest) return false;
   bool packageVerified=VerifyScrcpyPackage(packageDirectory,manifestPath);
#endif
   if(!String.Equals(Path.GetFullPath(scrcpyExecutable),Path.GetFullPath(Path.Combine(packageDirectory,"scrcpy.exe")),StringComparison.OrdinalIgnoreCase)||!packageVerified||!String.Equals(Path.GetFullPath(serverJar),Path.GetFullPath(Path.Combine(packageDirectory,"scrcpy-server")),StringComparison.OrdinalIgnoreCase)) return false;
   return true;
  }
  static bool ParseVersion(string value,out int parsed) { parsed=0; return value!=null&&value.Length==4&&Int32.TryParse(value,System.Globalization.NumberStyles.HexNumber,System.Globalization.CultureInfo.InvariantCulture,out parsed); }
  // No process is started until the actual bundled client/server compatibility,
  // selected transport and scrcpy dependencies have been checked safely.
  public static Process Start(string executable, string adbExecutable, ScrcpyLaunchPlan plan) {
   throw new NotSupportedException("scrcpy launch is disabled for shared production ADB");
  }
#if WEA_Z2R_TEST
  // Dedicated test build only. An explicitly selected transport is checked
  // immediately before launch; this is not a production gate.
  public static Process StartZ2RTest(string executable,string adbExecutable,LaunchCommand command,string scrcpyManifest,string adbManifest,Func<bool> canStart=null) {
   return StartChecked(executable,adbExecutable,command,scrcpyManifest,adbManifest,canStart);
  }
#endif
  static Process StartChecked(string executable,string adbExecutable,LaunchCommand command,string scrcpyManifest,string adbManifest,Func<bool> canStart,Action<string> observeOutput=null,bool guiApp=false,string draftPipe=null) {
   if(command==null||String.IsNullOrWhiteSpace(command.Transport)) throw new ArgumentException("An explicitly selected ADB transport is required");
   return StartCheckedRuntime(executable,adbExecutable,command.Transport,command.ImeMode,scrcpyManifest,adbManifest,canStart,
    ()=>{
     var start=guiApp
      ?CreateGuiAppStartInfo(executable,adbExecutable,command.Plan,IsPatchedInputManifest(scrcpyManifest),command.ForwardAudio)
      :CreateStartInfo(executable,adbExecutable,command.Plan);
     if(!String.IsNullOrEmpty(command.WindowTitle)) start.ArgumentList.Add("--window-title="+command.WindowTitle);
     return WithLocalDraft(start,scrcpyManifest,draftPipe);
    },observeOutput);
  }
  internal static bool DeclaresNativeTextClipboard(string manifest) => DraftCapability(manifest, "nativeTextClipboard") && !DraftCapability(manifest, "pairedReverseClipboard");
  internal static bool DeclaresLocalDraft(string manifest) => DraftCapability(manifest, "localDraftPipe");
  internal static bool DeclaresDraftEnter(string manifest) => DeclaresLocalDraft(manifest) && DraftCapability(manifest, "localDraftEnter");
  internal static bool DeclaresDraftReverse(string manifest) => DeclaresLocalDraft(manifest) && DraftCapability(manifest, "pairedReverseClipboard");
  private static bool DraftCapability(string manifest,string capability) {
#if WEA_LOCAL_DRAFT_PREVIEW
   try {
    using var doc=System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(manifest));
    return doc.RootElement.ValueKind==System.Text.Json.JsonValueKind.Object &&
     doc.RootElement.TryGetProperty(capability,out var enabled) &&
     enabled.ValueKind==System.Text.Json.JsonValueKind.True;
   } catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException ||
                               ex is ArgumentException || ex is System.Text.Json.JsonException) { return false; }
#else
   return false;
#endif
  }
  internal static ProcessStartInfo WithLocalDraft(ProcessStartInfo start,string manifest,string pipe) {
#if WEA_LOCAL_DRAFT_PREVIEW
   if(pipe!=null && System.Text.RegularExpressions.Regex.IsMatch(pipe,@"\Awea-draft-[0-9a-f]{32}\z") &&
      DeclaresLocalDraft(manifest))
    start.Environment["WEA_DRAFT_PIPE"]=pipe;
#endif
   return start;
  }

  static Process StartCheckedRuntime(string executable,string adbExecutable,string transport,bool imeMode,string scrcpyManifest,string adbManifest,Func<bool> canStart,Func<ProcessStartInfo> makeStartInfo,Action<string> observeOutput=null) {
   using var doc=System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(adbManifest));
   string expected=doc.RootElement.GetProperty("adbProtocolVersion").GetString();
   bool CheckHash(string path,string property) {
    string expectedHash=doc.RootElement.GetProperty(property).GetString();
    using var hash=System.Security.Cryptography.SHA256.Create();using var stream=File.OpenRead(path);
    return String.Equals(expectedHash,BitConverter.ToString(hash.ComputeHash(stream)).Replace("-","").ToLowerInvariant(),StringComparison.Ordinal);
   }
   string adbDir=Path.GetDirectoryName(adbExecutable);
   if(!CheckHash(adbExecutable,"adbExeSha256")||!CheckHash(Path.Combine(adbDir,"AdbWinApi.dll"),"adbWinApiSha256")||!CheckHash(Path.Combine(adbDir,"AdbWinUsbApi.dll"),"adbWinUsbApiSha256")) throw new InvalidOperationException("ADB test package hash mismatch");
   string host=QueryHostVersion("127.0.0.1",5037,2000);
   var devices=AdbHostDiscovery.DiscoverRunningServer(3000);
   if(!ValidateLaunchPreconditions(expected,host,expected,devices,transport,executable,adbExecutable,Path.Combine(Path.GetDirectoryName(executable),"scrcpy-server"),scrcpyManifest,imeMode)) throw new InvalidOperationException("ADB or device test preconditions failed");
   var startInfo=makeStartInfo();
   if(canStart!=null&&!canStart())throw new TimeoutException("Launch authorization expired or the confirmed device binding changed before launch.");
   if(observeOutput==null)
    return Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start scrcpy");
   startInfo.RedirectStandardOutput=true;
   startInfo.RedirectStandardError=true;
   var child=new Process { StartInfo=startInfo };
   child.OutputDataReceived+=(_,e)=>{if(e.Data!=null)observeOutput(e.Data);};
   child.ErrorDataReceived+=(_,e)=>{if(e.Data!=null)observeOutput(e.Data);};
   try {
    if(!child.Start())throw new InvalidOperationException("Failed to start scrcpy");
    child.BeginOutputReadLine();
    child.BeginErrorReadLine();
    return child;
   } catch { child.Dispose(); throw; }
  }
 }
}
