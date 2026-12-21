using System.Diagnostics;
using System.Reflection;
using System.IO;

if(args.Contains("--fixture-child")) { Console.ReadLine(); return; }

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

void AudioApp(Guid id,string package,string epoch,bool requested,Action<bool,Action<Process>> launch) =>
    method.Invoke(null,new object[]{id,package,"test-device",epoch,requested,launch});
void AudioMirror(Guid id,string epoch,bool requested,Action<bool,Action<Process>> launch) =>
    mirrorMethod.Invoke(null,new object[]{id,"test-device",epoch,requested,launch});
var group=Guid.NewGuid();
using var primary=Process.Start(childStart)!;
using var follower=Process.Start(childStart)!;
using var third=Process.Start(childStart)!;
try {
    AudioApp(group,"org.example.one","1",true,(audio,track)=>{ Check(audio,"first virtual window acquires audio"); track(primary); });
    AudioMirror(group,"1",true,(audio,track)=>{ Check(!audio,"subsequent mirror cannot acquire second channel"); track(follower); });
    primary.StandardInput.WriteLine(); Check(primary.WaitForExit(5000),"first audio owner closes");
    AudioApp(group,"org.example.three","2",true,(audio,track)=>{ Check(!audio,"closing first while another window remains does not reopen audio"); track(third); });
    follower.StandardInput.WriteLine(); Check(follower.WaitForExit(5000),"second window closes");
    third.StandardInput.WriteLine(); Check(third.WaitForExit(5000),"last window closes");
    AudioMirror(group,"3",true,(audio,_)=>Check(audio,"all closed resets audio decision for new group"));
} finally {
    foreach(var p in new[]{primary,follower,third}) if(!p.HasExited){p.StandardInput.WriteLine();p.WaitForExit(5000);}
}
var muted=Guid.NewGuid();
AudioMirror(muted,"1",false,(audio,_)=>Check(!audio,"silent first window starts no audio"));
AudioApp(muted,"org.example.one","1",true,(audio,_)=>Check(!audio,"later opt in cannot enable silent group"));
AudioApp(Guid.NewGuid(),"org.example.one","1",true,(audio,_)=>Check(audio,"other device has independent audio group"));
var stale=Guid.NewGuid();
using var staleChild=Process.Start(childStart)!;
try {
    AudioApp(stale,app,"1",true,(audio,track)=>{Check(audio,"old epoch has audio owner");track(staleChild);});
    AudioApp(stale,app,"2",true,(audio,_)=>Check(!audio,"epoch change cannot open second audio channel before old child exits"));
} finally { staleChild.StandardInput.WriteLine(); staleChild.WaitForExit(5000); }
var retry=Guid.NewGuid();
try { AudioApp(retry,app,"1",true,(audio,_)=>{Check(audio,"failed first reserves audio");throw new IOException("fixture");}); }
catch(TargetInvocationException ex) when(ex.InnerException is IOException) {}
AudioApp(retry,app,"1",true,(audio,_)=>Check(audio,"failed start releases audio reservation for retry"));
var parallel=Guid.NewGuid(); int audioCount=0;
Parallel.For(0,24,i=>AudioApp(parallel,"org.example.app"+i,"1",true,(audio,_)=>{if(audio)Interlocked.Increment(ref audioCount);}));
Check(audioCount==1,"parallel starts can grant exactly one audio channel");