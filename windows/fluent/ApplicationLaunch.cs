using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using Wea.Core;

namespace Wea.Fluent {
 // Shared by CLI and the application page. Launcher remains fail-closed until
 // the shared ADB lifecycle boundary is approved and demonstrably enforced.
 internal static class ApplicationLaunch {
#if WEA_Z2R_TEST
  internal static bool TestEnabled => true;
  internal static bool ImeTestAvailable {
   get { string root=AppContext.BaseDirectory;return ScrcpyApplicationLauncher.VerifyImeTestPackage(Path.Combine(root,"scrcpy-ime"),Path.Combine(root,"scrcpy-ime-test-manifest.json")); }
  }
#else
  internal static bool TestEnabled => false;
  internal static bool ImeTestAvailable => false;
#endif
  internal static void Start(LaunchCommand command) => Start(command,null);
  internal static void StartMirror(string transport,string epoch,Guid placementDeviceId,Func<bool> canStart,Func<bool> canNavigate,Action<Process> opened=null,Func<bool> reverseSelected=null,bool nativeClipboard=false,bool forwardAudio=false) {
   if(placementDeviceId==Guid.Empty||string.IsNullOrWhiteSpace(epoch)||canStart==null||!canStart())
    throw new InvalidOperationException("Mirror window reuse requires a confirmed target.");
   RunMirrorSlot(placementDeviceId,transport,epoch,forwardAudio,
    (audio,track)=>StartNewMirror(transport,epoch,placementDeviceId,canStart,canNavigate,opened,reverseSelected,nativeClipboard,audio,track));
  }
  static void StartNewMirror(string transport,string epoch,Guid placementDeviceId,Func<bool> canStart,
      Func<bool> canNavigate,Action<Process> opened,Func<bool> reverseSelected,bool nativeClipboard,bool forwardAudio,Action<Process> track) {
   string root=AppContext.BaseDirectory;
   var placement=AppWindowPlacement.CreateMirror(placementDeviceId);
   var nav=AppWindowNavigation.PrepareMirror(transport,epoch,canNavigate);
#if WEA_LOCAL_DRAFT_PREVIEW
   string draftPipe=nav?.PrepareLocalDraft(placementDeviceId, Path.Combine(root,"scrcpy-test-manifest.json"), reverseSelected);
#else
   const string draftPipe=null;
#endif
   // A tracker failure can suppress navigation without disabling local window placement.
   if(nav==null && placement!=null) nav=AppWindowNavigation.PreparePlacementOnly();
   try {
    var child=ScrcpyApplicationLauncher.StartConfirmedMirror(Path.Combine(root,"scrcpy","scrcpy.exe"),Path.Combine(root,"platform-tools","adb.exe"),transport,Path.Combine(root,"scrcpy-test-manifest.json"),Path.Combine(root,"adb-test-manifest.json"),canStart,draftPipe,nativeClipboard,forwardAudio);
    track(child);
    opened?.Invoke(child);
    if(nav==null)child.Dispose();
    else nav.Attach(child,ScrcpyApplicationLauncher.MirrorWindowTitle,placement);
   } catch { nav?.Dispose(); throw; }
  }
  internal static void StartShortcut(LaunchCommand command,Func<bool> canStart,byte[] iconPng=null,
     Func<bool> canNavigate=null,string transportEpoch=null,Action<Process> opened=null,Guid placementDeviceId=default) {
   if (placementDeviceId == Guid.Empty || string.IsNullOrWhiteSpace(transportEpoch) ||
       command == null || command.ImeMode) {
    StartNewShortcut(command,canStart,iconPng,canNavigate,transportEpoch,opened,placementDeviceId,forwardAudio:false);
    return;
   }
   if (canStart == null || !canStart())
    throw new InvalidOperationException("App window reuse requires a confirmed target.");
   RunAppSlot(placementDeviceId,command.Package,command.Transport,transportEpoch,command.ForwardAudio,
    (audio,track)=>StartNewShortcut(command,canStart,iconPng,canNavigate,transportEpoch,opened,placementDeviceId,track,audio));
  }

  static void RunAppSlot(Guid deviceId,string package,string transport,string epoch,bool requestedAudio,Action<bool,Action<Process>> launch) =>
   RunWindowSlot(deviceId,package,transport,epoch,requestedAudio,launch,false);

  // Empty package is reserved for the physical display, never a valid app ID.
  static void RunMirrorSlot(Guid deviceId,string transport,string epoch,bool requestedAudio,Action<bool,Action<Process>> launch) =>
   RunWindowSlot(deviceId,"",transport,epoch,requestedAudio,launch,true);

  static void RunWindowSlot(Guid deviceId,string package,string transport,string epoch,bool requestedAudio,Action<bool,Action<Process>> launch,bool mirror) {
   var key=(deviceId, package);
   AppSlot slot;
   lock(AppSlots) {
    if(ClosingAppWindows.TryGetValue((deviceId,transport,epoch),out var closeMirror) && (!mirror || closeMirror))
     throw new InvalidOperationException("Display windows are closing.");
    if(AppSlots.TryGetValue(key,out var existing) && (existing.Process==null || !existing.Process.WaitForExit(0))) {
     bool sameSession=existing.Transport==transport && existing.Epoch==epoch;
     // The first request owns startup, including the time before a native handle exists.
     if(sameSession) {
      if(existing.Process!=null) RestoreAppWindow(existing.Process);
      return;
     }
     // Do not focus an old transport or launch a second physical display while it is closing.
     if(mirror) throw new InvalidOperationException("Previous mirror session is still open.");
    }
    // Only the visual window is reserved here. Device-wide audio is separately owned by MainWindow.
    slot=new AppSlot(deviceId,transport,epoch);
    AppSlots[key]=slot;
   }
   try { launch(false,child=>TrackAppWindow(key,slot,child));
   } catch {
    lock(AppSlots) {
     if(slot.Process==null && AppSlots.TryGetValue(key,out var current) && ReferenceEquals(current,slot))
      AppSlots.Remove(key);
    }
    throw;
   }
  }

  sealed class AppSlot(Guid deviceId,string transport,string epoch) {
   internal readonly Guid DeviceId=deviceId;
   internal readonly string Transport=transport, Epoch=epoch;
   internal Process Process;
  }
  static readonly System.Collections.Generic.Dictionary<(Guid DeviceId,string Package),AppSlot> AppSlots=new();
  // Keep legacy close-windows virtual-only. The new action explicitly includes the mirror.
  static readonly System.Collections.Generic.Dictionary<(Guid DeviceId,string Transport,string Epoch),bool> ClosingAppWindows=new();
  static bool IsDisplaySlot((Guid DeviceId,string Package) key, AppSlot slot, Guid deviceId,string transport,string epoch,bool includeMirror) =>
   key.DeviceId==deviceId && (includeMirror || key.Package.Length>0) && slot.Transport==transport && slot.Epoch==epoch;
  static int WindowCount(Guid deviceId,string transport,string epoch,bool includeMirror) {
   lock(AppSlots) return System.Linq.Enumerable.Count(AppSlots,p=>IsDisplaySlot(p.Key,p.Value,deviceId,transport,epoch,includeMirror));
  }
  internal static int VirtualWindowCount(Guid deviceId,string transport,string epoch) => WindowCount(deviceId,transport,epoch,false);
  internal static int DisplayWindowCount(Guid deviceId,string transport,string epoch) => WindowCount(deviceId,transport,epoch,true);
  internal static (int Virtual, int Total) DisplayWindowCounts(Guid deviceId,string transport,string epoch) {
   lock(AppSlots) return (VirtualWindowCount(deviceId,transport,epoch),DisplayWindowCount(deviceId,transport,epoch));
  }
  internal static Task<int> CloseVirtualWindowsAsync(Guid deviceId,string transport,string epoch,Func<bool> authorize) =>
   CloseDisplayWindowsCoreAsync(deviceId,transport,epoch,authorize,false);
  internal static Task<int> CloseDisplayWindowsAsync(Guid deviceId,string transport,string epoch,Func<bool> authorize) =>
   CloseDisplayWindowsCoreAsync(deviceId,transport,epoch,authorize,true);
  static async Task<int> CloseDisplayWindowsCoreAsync(Guid deviceId,string transport,string epoch,Func<bool> authorize,bool includeMirror) {
   var target=(deviceId,transport,epoch);
   lock(AppSlots) { if(!ClosingAppWindows.TryAdd(target,includeMirror)) return WindowCount(deviceId,transport,epoch,includeMirror); }
   var requested=new System.Collections.Generic.HashSet<AppSlot>();
   try {
    var until=Environment.TickCount64+4000;
    while(Environment.TickCount64<until && authorize()) {
     AppSlot[] slots;
     lock(AppSlots) slots=System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Select(
      System.Linq.Enumerable.Where(AppSlots,p=>IsDisplaySlot(p.Key,p.Value,deviceId,transport,epoch,includeMirror)),p=>p.Value));
     if(slots.Length==0) break;
     foreach(var slot in slots) {
      if(requested.Contains(slot) || !authorize()) continue;
      // Lock only while reading the tracked process and submitting WM_CLOSE;
      // the retained handle and HWND PID check prevent targeting reused PIDs.
      lock(AppSlots) {
       try {
        var process=slot.Process;
        if(process==null) continue;
        process.Refresh();
        var hwnd=process.MainWindowHandle;
        if(!process.HasExited && hwnd!=IntPtr.Zero && GetWindowThreadProcessId(hwnd,out uint pid)!=0 &&
           pid==(uint)process.Id && process.CloseMainWindow()) requested.Add(slot);
       } catch(Exception error) when(error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
      }
     }
     await Task.Delay(100).ConfigureAwait(false);
    }
    return WindowCount(deviceId,transport,epoch,includeMirror);
   } finally { lock(AppSlots) ClosingAppWindows.Remove(target); }
  }
  static void TrackAppWindow((Guid DeviceId,string Package) key,AppSlot slot,Process child) {
   var process=Process.GetProcessById(child.Id);
   try {
    // Open and hold a handle; validate the duplicate against the actual owned child.
    _=process.SafeHandle;
    if(process.StartTime!=child.StartTime) throw new InvalidOperationException("App child identity changed.");
    lock(AppSlots) slot.Process=process;
    process.Exited+=(_,_)=>{
     lock(AppSlots) {
      if(AppSlots.TryGetValue(key,out var current) && ReferenceEquals(current,slot)) AppSlots.Remove(key);
      slot.Process=null;
      process.Dispose();
     }
    };
    process.EnableRaisingEvents=true;
   } catch {
    lock(AppSlots) { slot.Process=null;process.Dispose(); }
    throw;
   }
  }
  static void RestoreAppWindow(Process process) {
   try {
    process.Refresh();
    var hwnd=process.MainWindowHandle;
    if(hwnd==IntPtr.Zero || process.HasExited || GetWindowThreadProcessId(hwnd,out uint pid)==0 ||
       pid!=(uint)process.Id) return;
    if(IsIconic(hwnd)) ShowWindowAsync(hwnd,9); // SW_RESTORE
    SetForegroundWindow(hwnd);
   } catch(Exception error) when(error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
  }
  [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);
  [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr window,int command);
  [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);

  static void StartNewShortcut(LaunchCommand command,Func<bool> canStart,byte[] iconPng,
     Func<bool> canNavigate,string transportEpoch,Action<Process> opened,Guid placementDeviceId,Action<Process> track=null,bool forwardAudio=false) {
   string root=AppContext.BaseDirectory;
   var nav=AppWindowNavigation.Prepare(command?.Transport,transportEpoch,canNavigate,package:command?.Package,
       reopenWindow:canNavigate==null?null:old=>ReopenOwnedShortcutAsync(old,command,iconPng,canNavigate,transportEpoch,opened,placementDeviceId));
#if WEA_LOCAL_DRAFT_PREVIEW
   string draftPipe=nav?.PrepareLocalDraft(placementDeviceId, Path.Combine(root,"scrcpy-test-manifest.json"));
#else
   const string draftPipe=null;
#endif
   var placement=AppWindowPlacement.Create(placementDeviceId,command?.Package,
       command?.Plan != null && System.Linq.Enumerable.Contains(command.Plan.Arguments,"--flex-display"));
   try {
    Action<string> output=nav==null?null:nav.ObserveScrcpyOutput;
    if(nav==null && placement!=null) nav=AppWindowNavigation.PreparePlacementOnly();
    var child=ScrcpyApplicationLauncher.StartConfirmedShortcut(Path.Combine(root,"scrcpy","scrcpy.exe"),Path.Combine(root,"platform-tools","adb.exe"),command.WithForwardAudio(forwardAudio),Path.Combine(root,"scrcpy-test-manifest.json"),Path.Combine(root,"adb-test-manifest.json"),canStart,output,draftPipe);
    track?.Invoke(child);
    opened?.Invoke(child);
    if(nav==null) { AppWindowIcon.Apply(child, command.WindowTitle, iconPng); return; }
    // The observer keeps the original Process and its log pipes; icon setup owns a separate handle.
    if(iconPng!=null) {
     Process iconProcess=null;
     try {
      iconProcess=Process.GetProcessById(child.Id);
      if(iconProcess.StartTime==child.StartTime) {
       AppWindowIcon.Apply(iconProcess,command.WindowTitle,iconPng);
       iconProcess=null;
      }
     } catch(Exception e) when(e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
     finally { iconProcess?.Dispose(); }
    }
    nav.Attach(child,command.WindowTitle,placement);
   } catch { nav?.Dispose(); throw; }
  }
  // Explicitly requested restart of this one scrcpy child. Do not force-stop any Android app,
  // kill a process, mutate ADB, or relaunch after the originating session changes.
  static async Task<bool> ReopenOwnedShortcutAsync(Process old,LaunchCommand command,byte[] iconPng,
      Func<bool> authorize,string epoch,Action<Process> opened,Guid placementDeviceId) {
   bool closed=false;
   try {
    if(!await Task.Run(authorize).ConfigureAwait(false))return false;
    old.Refresh();
    IntPtr window=old.MainWindowHandle;
    if(old.HasExited||window==IntPtr.Zero||old.MainWindowTitle!=command.WindowTitle||
       GetWindowThreadProcessId(window,out uint pid)==0||pid!=(uint)old.Id||
       !old.CloseMainWindow())return false;
    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(4));
    await old.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
    closed=true;
    await Task.Run(()=>StartShortcut(command.WithForwardAudio(placementDeviceId!=Guid.Empty && new Wea.App.DeviceCardPins().ShouldForwardAudio(placementDeviceId,command.Package)),authorize,iconPng,authorize,epoch,opened,placementDeviceId)).ConfigureAwait(false);
    return true;
   } catch(Exception error) when(error is InvalidOperationException or IOException or ArgumentException or
        TimeoutException or OperationCanceledException or System.ComponentModel.Win32Exception) {
    if(closed) {
     var ui=System.Windows.Application.Current?.Dispatcher;
     if(ui!=null&&!ui.HasShutdownStarted)_=ui.BeginInvoke(new Action(()=>System.Windows.MessageBox.Show(
         "\u65E0\u6CD5\u91CD\u5F00\u8FD9\u4E2A APP\uFF0C\u8BF7\u786E\u8BA4\u539F\u624B\u673A\u4ECD\u5DF2\u8FDE\u63A5\uFF0C\u518D\u4ECE\u5E94\u7528\u7BA1\u7406\u542F\u52A8\u3002","WEA")));
    }
    return false;
   }
  }
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window,out uint pid);

  internal static Process StartDeviceAudio(string transport,Func<bool> authorize) {
   string root=AppContext.BaseDirectory;
   return ScrcpyApplicationLauncher.StartConfirmedDeviceAudio(Path.Combine(root,"scrcpy","scrcpy.exe"),
    Path.Combine(root,"platform-tools","adb.exe"),transport,Path.Combine(root,"scrcpy-test-manifest.json"),
    Path.Combine(root,"adb-test-manifest.json"),authorize);
  }
  internal static Process StartScreenOff(string transport,Func<bool> authorize) {
   string root=AppContext.BaseDirectory;
   return ScrcpyApplicationLauncher.StartConfirmedScreenOff(Path.Combine(root,"scrcpy","scrcpy.exe"),
    Path.Combine(root,"platform-tools","adb.exe"),transport,Path.Combine(root,"scrcpy-test-manifest.json"),
    Path.Combine(root,"adb-test-manifest.json"),authorize);
  }
  internal static void StartNotification(LaunchCommand command,Func<bool> canStart,byte[] iconPng=null) {
   string root=AppContext.BaseDirectory;
   if(command==null||command.ImeMode||canStart==null)throw new InvalidOperationException("Notification launch requires an authorized standard client.");
   var child=ScrcpyApplicationLauncher.StartConfirmedNotification(Path.Combine(root,"scrcpy","scrcpy.exe"),Path.Combine(root,"platform-tools","adb.exe"),command.WithForwardAudio(false),Path.Combine(root,"scrcpy-test-manifest.json"),Path.Combine(root,"adb-test-manifest.json"),canStart);
   AppWindowIcon.Apply(child, command.WindowTitle, iconPng);
  }
  internal static void Start(LaunchCommand command,Func<bool> canStart) {
   if(command==null) throw new ArgumentNullException(nameof(command));
   string root=AppContext.BaseDirectory;
   if(command.ImeMode&&!TestEnabled)throw new NotSupportedException("The IME client is restricted to a verified test build.");
   string clientDirectory=Path.Combine(root,command.ImeMode?"scrcpy-ime":"scrcpy");
   string scrcpy=Path.Combine(clientDirectory,"scrcpy.exe");
   string adb=Path.Combine(root,"platform-tools","adb.exe");
#if WEA_Z2R_TEST
   string manifest=Path.Combine(root,command.ImeMode?"scrcpy-ime-test-manifest.json":"scrcpy-test-manifest.json");
   using var child=ScrcpyApplicationLauncher.StartZ2RTest(scrcpy,adb,command,manifest,Path.Combine(root,"adb-test-manifest.json"),canStart);
#else
   using var child=ScrcpyApplicationLauncher.Start(scrcpy,adb,command.Plan);
#endif
  }
 }
}
