using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace Wea.Core {
 public sealed class AdbResult { public int ExitCode; public string Output; public string Error; }
 public interface IAdb { AdbResult Run(params string[] arguments); AdbResult RunWithInput(string input, params string[] arguments); }
 public sealed class AdbProcess : IAdb {
  readonly string path;
  public AdbProcess(string executable) { path=executable; }
  // Windows CommandLineToArgvW-compatible quoting; never invoke a shell.
  public static string Quote(string s) {
   if (s == null) throw new ArgumentNullException("s");
   var b=new StringBuilder("\""); int slashes=0;
   foreach(char c in s) { if(c=='\\') { slashes++; continue; } if(c=='\"') { b.Append('\\',slashes*2+1); b.Append(c); } else { b.Append('\\',slashes); b.Append(c); } slashes=0; }
   b.Append('\\',slashes*2); b.Append('"'); return b.ToString();
  }
  public AdbResult Run(params string[] arguments) { return RunWithInput(null, arguments); }
  public AdbResult RunWithInput(string input, params string[] arguments) {
   var a=new StringBuilder(); foreach(var x in arguments) { if(a.Length>0)a.Append(' '); a.Append(Quote(x)); }
   var start=new ProcessStartInfo(path,a.ToString()); start.UseShellExecute=false; start.CreateNoWindow=true; start.RedirectStandardOutput=true; start.RedirectStandardError=true; start.RedirectStandardInput=input!=null;
   using(var p=new Process()) { p.StartInfo=start; var output=new StringBuilder(); var error=new StringBuilder(); p.OutputDataReceived+=(s,e)=>{if(e.Data!=null)lock(output)output.AppendLine(e.Data);}; p.ErrorDataReceived+=(s,e)=>{if(e.Data!=null)lock(error)error.AppendLine(e.Data);}; p.Start(); if(input!=null){p.StandardInput.WriteLine(input);p.StandardInput.Close();} p.BeginOutputReadLine(); p.BeginErrorReadLine(); if(!p.WaitForExit(15000)) { try {p.Kill();} catch(InvalidOperationException) {} throw new TimeoutException("ADB command timed out"); } p.WaitForExit(); return new AdbResult { ExitCode=p.ExitCode,Output=output.ToString(),Error=error.ToString() }; }
  }
 }
 public sealed class AdbDevice { public string Transport; public string State; public string Model; public string TransportId; }
 public static class DeviceList {
  public static List<AdbDevice> Parse(string output) {
   var result=new List<AdbDevice>();
   foreach(string raw in output.Split(new[]{'\r','\n'},StringSplitOptions.RemoveEmptyEntries)) {
    string line=raw.Trim(); if(line.StartsWith("List of devices") || line.StartsWith("*") || line.StartsWith("adb server"))continue;
    var parts=line.Split((char[])null,StringSplitOptions.RemoveEmptyEntries); if(parts.Length<2)continue;
    var d=new AdbDevice{Transport=parts[0],State=parts[1]};
    for(int i=2;i<parts.Length;i++) {if(parts[i].StartsWith("model:"))d.Model=parts[i].Substring(6); if(parts[i].StartsWith("transport_id:"))d.TransportId=parts[i].Substring(13);}
    result.Add(d);
   } return result;
  }
 }
 public sealed class DeviceEnvironment { public string Model; public string Manufacturer; public string AndroidRelease; public string SdkVersion; public string Abi; }
 public sealed class DeviceManager {
  readonly IAdb adb; public DeviceManager(IAdb client){adb=client;}
  public List<AdbDevice> Discover(){var r=adb.Run("devices","-l"); if(r.ExitCode!=0)throw new InvalidOperationException(r.Error); return DeviceList.Parse(r.Output);}
  // Read-only metadata, routed through the selected ADB transport. This performs no
  // installation, setting changes, device probing outside ADB, or identity inference.
  public DeviceEnvironment InspectEnvironment(string transport){
   ValidateTransport(transport);
   return new DeviceEnvironment{Model=GetProperty(transport,"ro.product.model"),Manufacturer=GetProperty(transport,"ro.product.manufacturer"),AndroidRelease=GetProperty(transport,"ro.build.version.release"),SdkVersion=GetProperty(transport,"ro.build.version.sdk"),Abi=GetProperty(transport,"ro.product.cpu.abi")};
  }
  string GetProperty(string transport,string property){var r=adb.Run("-s",transport,"shell","getprop",property);if(r.ExitCode!=0)throw new InvalidOperationException("ADB environment inspection failed: "+r.Error.Trim());string value=r.Output.Trim();if(value.Length>1024)throw new InvalidOperationException("Unexpected device property length");return value;}
  static void ValidateTransport(string transport){if(String.IsNullOrWhiteSpace(transport)||transport.Length>512||transport.StartsWith("-"))throw new ArgumentException("Invalid ADB transport");foreach(char c in transport)if(Char.IsWhiteSpace(c)||Char.IsControl(c))throw new ArgumentException("Invalid ADB transport");}
  // Read-only package inventory; display labels and icons require further Android-side support.
  public List<string> ListPackages(string transport){
   ValidateTransport(transport);var r=adb.Run("-s",transport,"shell","pm","list","packages");
   if(r.ExitCode!=0)throw new InvalidOperationException("ADB package listing failed: "+(r.Error??"").Trim());
   return ParsePackages(r.Output??"");
  }
  public static List<string> ParsePackages(string output){
   var names=new SortedSet<string>(StringComparer.Ordinal);
   foreach(var raw in output.Split(new[]{'\r','\n'},StringSplitOptions.RemoveEmptyEntries)){
    string line=raw.Trim();if(!line.StartsWith("package:",StringComparison.Ordinal))continue;
    string name=line.Substring(8);if(name.Length==0 || name.Length>255)continue;
    bool valid=true;foreach(char c in name)if(!(c>='a'&&c<='z') && !(c>='A'&&c<='Z') && !(c>='0'&&c<='9') && c!='_' && c!='.'){valid=false;break;}
    if(valid)names.Add(name);
   }
   return new List<string>(names);
  }
  public AdbResult Connect(string endpoint){ValidateEndpoint(endpoint); return adb.Run("connect",endpoint);}
  public AdbResult Pair(string endpoint,string code){ValidateEndpoint(endpoint); if(String.IsNullOrEmpty(code) || code.Length!=6)throw new ArgumentException("Pairing code must be six digits"); foreach(char c in code)if(c<'0'||c>'9')throw new ArgumentException("Pairing code must be six digits"); return adb.RunWithInput(code,"pair",endpoint);}
  static void ValidateEndpoint(string endpoint){if(String.IsNullOrWhiteSpace(endpoint)||endpoint.Length>255||endpoint.StartsWith("-"))throw new ArgumentException("Invalid endpoint"); foreach(char c in endpoint) if(Char.IsWhiteSpace(c)||Char.IsControl(c))throw new ArgumentException("Invalid endpoint");}
 }
}
