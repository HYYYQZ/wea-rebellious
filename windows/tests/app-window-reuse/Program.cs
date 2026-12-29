using System.Diagnostics;
using System.Reflection;
using System.IO;

if(args.Contains("--fixture-child")) { Console.ReadLine(); return; }
if(args.Contains("--fixture-window")) {
    var thread=new Thread(()=>{var app=new System.Windows.Application(); app.Run(new System.Windows.Window { Title="WEA isolated fixture", Width=240, Height=120 });});
    thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join(); return;
}

var method = Assembly.Load("WEA").GetType("Wea.Fluent.ApplicationLaunch", true)!
    .GetMethod("RunAppSlot", BindingFlags.Static | BindingFlags.NonPublic)!;
void Request(Guid device,string package,string transport,string epoch,Action enter) =>
    method.Invoke(null, new object[] { device,package,transport,epoch,false,(Action<bool,Action<Process>>)((_,_)=>enter()) });
void Check(bool result,string name) {
    if(!result) throw new Exception(name);
    Console.WriteLine("PASS " + name);
}
var a=Guid.NewGuid(); var b=Guid.NewGuid(); const string app="org.example.app"; int launches=0;
using var started=new ManualResetEventSlim(); using var release=new ManualResetEventSlim();
var first=Task.Run(()=>Request(a,app,"fixture-a","1",()=>{Interlocked.Increment(ref launches);started.Set();release.Wait(TimeSpan.FromSeconds(10));}));
if(!started.Wait(TimeSpan.FromSeconds(10))) throw new Exception("First request did not reserve");
try {
    Parallel.For(0,30,_=>Request(a,app,"fixture-a","1",()=>Interlocked.Increment(ref launches)));
    Check(launches==1,"pending duplicate requests coalesce");
    Request(a,"org.example.other","fixture-a","1",()=>Interlocked.Increment(ref launches));
    Request(b,app,"fixture-b","1",()=>Interlocked.Increment(ref launches));
    Check(launches==3,"different app and different device remain independent");
    Request(a,app,"fixture-a","2",()=>Interlocked.Increment(ref launches));
    Check(launches==4,"stale transport epoch is not reused");
} finally { release.Set(); await first; }
var failed=Guid.NewGuid();
try { Request(failed,app,"fixture-f","1",()=>throw new IOException("synthetic")); }
catch(TargetInvocationException ex) when(ex.InnerException is IOException) {}
Request(failed,app,"fixture-f","1",()=>Interlocked.Increment(ref launches));
Check(launches==5,"launch failure releases reservation for retry");

var owned=Guid.NewGuid();
var childStart=new ProcessStartInfo(Environment.ProcessPath!) {
    UseShellExecute=false, CreateNoWindow=true, RedirectStandardInput=true
};
if(Path.GetFileNameWithoutExtension(Environment.ProcessPath).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
    childStart.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
childStart.ArgumentList.Add("--fixture-child");
using var child=Process.Start(childStart)!;
try {
    method.Invoke(null, new object[] { owned,app,"fixture-owned","1",false,(Action<bool,Action<Process>>)((_,track)=>track(child)) });
    Request(owned,app,"fixture-owned","1",()=>Interlocked.Increment(ref launches));
    Check(launches==5,"existing owned child is reused even before it has a window");
} finally {
    child.StandardInput.WriteLine();
    if(!child.WaitForExit(5000)) throw new Exception("Fixture child did not exit");
}
Request(owned,app,"fixture-owned","1",()=>Interlocked.Increment(ref launches));
Check(launches==6,"closed owned child does not block deliberate reopen");

var mirrorMethod = Assembly.Load("WEA").GetType("Wea.Fluent.ApplicationLaunch", true)!
    .GetMethod("RunMirrorSlot", BindingFlags.Static | BindingFlags.NonPublic)!;
void Mirror(Guid id,string transport,string epoch,Action<Action<Process>> launch) =>
    mirrorMethod.Invoke(null,new object[]{id,transport,epoch,false,(Action<bool,Action<Process>>)((_,track)=>launch(track))});
var mirrorDevice=Guid.NewGuid(); int mirrors=0;
using var mirrorStarted=new ManualResetEventSlim(); using var mirrorRelease=new ManualResetEventSlim();
var pendingMirror=Task.Run(()=>Mirror(mirrorDevice,"fixture-mirror","1",_=>{
    Interlocked.Increment(ref mirrors); mirrorStarted.Set(); mirrorRelease.Wait(TimeSpan.FromSeconds(10));
}));
if(!mirrorStarted.Wait(TimeSpan.FromSeconds(10))) throw new Exception("Mirror did not reserve");
try {
    Parallel.For(0,30,_=>Mirror(mirrorDevice,"fixture-mirror","1",_=>Interlocked.Increment(ref mirrors)));
    Check(mirrors==1,"mirror reservation coalesces concurrent clicks");
    bool staleRejected=false;
    try { Mirror(mirrorDevice,"fixture-mirror","2",_=>Interlocked.Increment(ref mirrors)); }
    catch(TargetInvocationException ex) when(ex.InnerException is InvalidOperationException) {staleRejected=true;}
    Check(staleRejected && mirrors==1,"stale mirror session cannot duplicate or be reused");
    Request(mirrorDevice,app,"fixture-mirror","1",()=>Interlocked.Increment(ref mirrors));
    Mirror(Guid.NewGuid(),"fixture-other","1",_=>Interlocked.Increment(ref mirrors));
    Check(mirrors==3,"mirror slots isolated from app slots and other devices");
} finally {mirrorRelease.Set(); await pendingMirror;}
var mirrorLive=Guid.NewGuid();
using var mirrorChild=Process.Start(childStart)!;
try {
    Mirror(mirrorLive,"fixture-live","1",track=>{track(mirrorChild); mirrors++;});
    Mirror(mirrorLive,"fixture-live","1",_=>mirrors++);
    Check(mirrors==4,"existing mirror reused");
} finally {mirrorChild.StandardInput.WriteLine(); if(!mirrorChild.WaitForExit(5000)) throw new Exception("Mirror child did not exit"); }
Mirror(mirrorLive,"fixture-live","2",_=>mirrors++);
Check(mirrors==5,"closed mirror can deliberately reopen");

var closeType=Assembly.Load("WEA").GetType("Wea.Fluent.ApplicationLaunch",true)!;
var closeMethod=closeType.GetMethod("CloseVirtualWindowsAsync",BindingFlags.Static|BindingFlags.NonPublic)!;
Task<int> CloseVirtual(Guid id,string transport,string epoch,Func<bool> current)=>
    (Task<int>)closeMethod.Invoke(null,new object[]{id,transport,epoch,current})!;
var countMethod=closeType.GetMethod("VirtualWindowCount",BindingFlags.Static|BindingFlags.NonPublic)!;
int VirtualCount(Guid id,string transport,string epoch)=>(int)countMethod.Invoke(null,new object[]{id,transport,epoch})!;
var closeDisplaysMethod=closeType.GetMethod("CloseDisplayWindowsAsync",BindingFlags.Static|BindingFlags.NonPublic)!;
Task<int> CloseDisplays(Guid id,string transport,string epoch,Func<bool> current)=>
    (Task<int>)closeDisplaysMethod.Invoke(null,new object[]{id,transport,epoch,current})!;
var displayCountMethod=closeType.GetMethod("DisplayWindowCount",BindingFlags.Static|BindingFlags.NonPublic)!;
int DisplayCount(Guid id,string transport,string epoch)=>(int)displayCountMethod.Invoke(null,new object[]{id,transport,epoch})!;
var windowStart=new ProcessStartInfo(Environment.ProcessPath!) {UseShellExecute=false,CreateNoWindow=true};
if(Path.GetFileNameWithoutExtension(Environment.ProcessPath).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
    windowStart.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
windowStart.ArgumentList.Add("--fixture-window");
var closeDevice=Guid.NewGuid();var otherDevice=Guid.NewGuid();
var fixtureWindows=Enumerable.Range(0,5).Select(_=>Process.Start(windowStart)!).ToArray();
try {
    var deadline=Environment.TickCount64+10000;
    while(fixtureWindows.Any(p=>{p.Refresh();return !p.HasExited && p.MainWindowHandle==IntPtr.Zero;}) && Environment.TickCount64<deadline) await Task.Delay(100);
    Check(fixtureWindows.All(p=>!p.HasExited && p.MainWindowHandle!=IntPtr.Zero),"isolated synthetic windows are ready");
    void Track(Guid id,string package,Process p)=>method.Invoke(null,new object[]{id,package,"fixture-close","1",false,(Action<bool,Action<Process>>)((_,track)=>track(p))});
    Track(closeDevice,app,fixtureWindows[0]); Track(closeDevice,"org.example.two",fixtureWindows[1]);
    Mirror(closeDevice,"fixture-close","1",track=>track(fixtureWindows[2]));
    Track(otherDevice,app,fixtureWindows[3]);
    Check(VirtualCount(closeDevice,"fixture-close","1")==2,"only owned virtual app windows are counted");
    Check(await CloseVirtual(closeDevice,"fixture-close","1",()=>false)==2 && fixtureWindows.All(p=>!p.HasExited),"invalidated session cannot close windows");
    Check(await CloseVirtual(closeDevice,"fixture-close","1",()=>true)==0,"owned app windows close and exit confirmed");
    Check(fixtureWindows[0].HasExited && fixtureWindows[1].HasExited && !fixtureWindows[2].HasExited && !fixtureWindows[3].HasExited,"mirror and other-device process remain untouched");
    Check(await CloseVirtual(closeDevice,"fixture-close","1",()=>true)==0,"repeat close is harmless");
    Check(DisplayCount(closeDevice,"fixture-close","1")==1,"mirror-only device has one closable display");
    Track(closeDevice,"org.example.three",fixtureWindows[4]);
    Check(DisplayCount(closeDevice,"fixture-close","1")==2 && VirtualCount(closeDevice,"fixture-close","1")==1,"all-display count includes mirror");
    Check(await CloseDisplays(closeDevice,"fixture-close","2",()=>true)==0 && !fixtureWindows[2].HasExited,"different epoch cannot close the mirror");
    Check(await CloseDisplays(closeDevice,"fixture-close","1",()=>false)==2 && !fixtureWindows[2].HasExited && !fixtureWindows[4].HasExited,"invalidated all-display request cannot close windows");
    Check(await CloseDisplays(closeDevice,"fixture-close","1",()=>true)==0,"all owned visual windows exit");
    Check(fixtureWindows[2].HasExited && fixtureWindows[4].HasExited && !fixtureWindows[3].HasExited,"mirror and app close without touching other device");
    Check(await CloseDisplays(closeDevice,"fixture-close","1",()=>true)==0,"repeated all-display close is harmless");
} finally {
    foreach(var process in fixtureWindows) { if(!process.HasExited) {process.CloseMainWindow(); if(!process.WaitForExit(5000)) process.Kill(); } process.Dispose(); }
}

void AudioApp(Guid id,string package,string epoch,bool requested,Action<bool,Action<Process>> launch) =>
    method.Invoke(null,new object[]{id,package,"test-device",epoch,requested,launch});
void AudioMirror(Guid id,string epoch,bool requested,Action<bool,Action<Process>> launch) =>
    mirrorMethod.Invoke(null,new object[]{id,"test-device",epoch,requested,launch});
var group=Guid.NewGuid();
var assembly=Assembly.Load("WEA");
var audioType=assembly.GetType("Wea.App.DeviceAudioProcess",true)!;
object NewGate()=>Activator.CreateInstance(audioType,nonPublic:true)!;
bool Install(object gate,Process p)=>(bool)audioType.GetMethod("Install",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(gate,new object[]{p})!;
bool Running(object gate)=>(bool)audioType.GetProperty("HasProcess",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(gate)!;
bool Stop(object gate)=>(bool)audioType.GetMethod("Stop",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(gate,null)!;
void Close(object gate)=>audioType.GetMethod("Close",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(gate,null);
var decision=assembly.GetType("Wea.App.DeviceAudioRunPolicy",true)!.GetMethod("ShouldRun",BindingFlags.Static|BindingFlags.NonPublic)!;
bool Desired(bool current,bool enabled,bool windows)=>(bool)decision.Invoke(null,new object[]{current,enabled,windows})!;
Check(Desired(true,true,true) && !Desired(true,false,true) && !Desired(true,true,false) && !Desired(false,true,true),"audio requires current device, explicit preference and live window");
var gate=NewGate();
using var primary=Process.Start(childStart)!;
using var follower=Process.Start(childStart)!;
using var helper=Process.Start(childStart)!;
try {
    AudioApp(group,"org.example.one","1",true,(audio,track)=>{ Check(!audio,"first virtual window never captures audio"); track(primary); });
    AudioMirror(group,"1",true,(audio,track)=>{ Check(!audio,"mirror never captures audio"); track(follower); });
    Check(Install(gate,helper) && Running(gate),"independent owned audio process starts");
    primary.StandardInput.WriteLine(); Check(primary.WaitForExit(5000),"first visual window closes");
    Check(!follower.HasExited && Running(gate) && Desired(true,true,!follower.HasExited),"first window closing leaves separate audio and follower alive");
    Check(Stop(gate)&&!Running(gate)&&!follower.HasExited,"real-time off stops only audio helper");
    using var restarted=Process.Start(childStart)!;
    Check(Install(gate,restarted)&&Running(gate),"real-time on can start separate audio while follower remains");
    using var duplicate=Process.Start(childStart)!;
    using var duplicateObserver=Process.GetProcessById(duplicate.Id); _=duplicateObserver.SafeHandle;
    Check(!Install(gate,duplicate)&&duplicateObserver.WaitForExit(5000)&&Running(gate),"overlapping capture is refused and rejected helper stopped");
    follower.StandardInput.WriteLine(); Check(follower.WaitForExit(5000),"last visual window closes");
    Check(!Desired(true,true,!follower.HasExited) && Stop(gate)&&!Running(gate),"last window releases independent audio");
    Close(gate);
    using var late=Process.Start(childStart)!;
    using var lateObserver=Process.GetProcessById(late.Id); _=lateObserver.SafeHandle;
    Check(!Install(gate,late)&&lateObserver.WaitForExit(5000)&&!Running(gate),"shutdown rejects and cleans a late startup");
} finally {
    Close(gate);
    foreach(var p in new[]{primary,follower}) if(!p.HasExited){p.StandardInput.WriteLine();p.WaitForExit(5000);}
}
AudioMirror(Guid.NewGuid(),"1",false,(audio,_)=>Check(!audio,"disabled preference never changes video launch audio"));
var parallel=Guid.NewGuid(); int audioCount=0;
Parallel.For(0,24,i=>AudioApp(parallel,"org.example.app"+i,"1",true,(audio,_)=>{if(audio)Interlocked.Increment(ref audioCount);}));
Check(audioCount==0,"all concurrent visual launches remain silent");