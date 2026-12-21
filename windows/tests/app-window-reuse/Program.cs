using System.Diagnostics;
using System.Reflection;
using System.IO;

if(args.Contains("--fixture-child")) { Console.ReadLine(); return; }

var method = Assembly.Load("WEA").GetType("Wea.Fluent.ApplicationLaunch", true)!
    .GetMethod("RunAppSlot", BindingFlags.Static | BindingFlags.NonPublic)!;
void Request(Guid device,string package,string transport,string epoch,Action enter) =>
    method.Invoke(null, new object[] { device,package,transport,epoch,(Action<Action<Process>>)(_=>enter()) });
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
    method.Invoke(null, new object[] { owned,app,"fixture-owned","1",(Action<Action<Process>>)(track=>track(child)) });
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
    mirrorMethod.Invoke(null,new object[]{id,transport,epoch,launch});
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
