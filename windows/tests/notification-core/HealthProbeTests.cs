using System.Text;
using Wea.Notification;

static class HealthProbeTests
{
 static int checks;
 static void Check(bool value,string message){checks++;if(!value)throw new Exception(message);}
 sealed class Sink : INotificationSink {public Task<bool> DeliverAsync(NotificationEvent value,CancellationToken token)=>Task.FromResult(true);}
 static async Task<bool> RetryUntil(Func<Task<bool>> predicate){for(int i=0;i<60;i++){if(await predicate())return true;await Task.Delay(10);}return false;}
 public static async Task RunAsync()
 {
  var good=new HealthProbeGate(_=>Task.FromResult(true),TimeSpan.FromMilliseconds(40));Check(await good.CheckAsync(),"healthy callback");
  var bad=new HealthProbeGate(_=>Task.FromResult(false),TimeSpan.FromMilliseconds(40));Check(!await bad.CheckAsync(),"unhealthy callback");
  var throws=new HealthProbeGate(_=>throw new InvalidOperationException(),TimeSpan.FromMilliseconds(40));Check(!await throws.CheckAsync(),"faulting callback");
  int count=0;var release=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
  var slow=new HealthProbeGate(_=>Interlocked.Increment(ref count)==1?release.Task:Task.FromResult(false),TimeSpan.FromMilliseconds(40));
  var watch=System.Diagnostics.Stopwatch.StartNew();Check(!await slow.CheckAsync().WaitAsync(TimeSpan.FromSeconds(3)) && watch.Elapsed<TimeSpan.FromSeconds(2),"timeout must return promptly");
  Check(!await slow.CheckAsync() && count==1,"unfinished probe must be quarantined");release.SetResult(true);
  Check(await RetryUntil(async()=>{var result=await slow.CheckAsync();return Volatile.Read(ref count)>=2 && !result;}),"stale success must not be reused");
  int blockedCount=0;var probeResult=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);var cancelRelease=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);var callbackDone=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
  var blocked=new HealthProbeGate(ct=>{if(Interlocked.Increment(ref blockedCount)>1)return Task.FromResult(true);ct.Register(()=>{cancelRelease.Task.GetAwaiter().GetResult();callbackDone.TrySetResult(true);});return probeResult.Task;},TimeSpan.FromMilliseconds(40));
  Check(!await blocked.CheckAsync().WaitAsync(TimeSpan.FromSeconds(3)),"blocked cancellation callback must not block deadline");probeResult.SetResult(true);Check(!await blocked.CheckAsync() && blockedCount==1,"probe stays quarantined while cancel callback is blocked");
  cancelRelease.SetResult(true);await callbackDone.Task.WaitAsync(TimeSpan.FromSeconds(3));Check(await RetryUntil(async()=>await blocked.CheckAsync() && Volatile.Read(ref blockedCount)>=2),"fresh probe after callback completes");
  int syncCount=0;var syncRelease=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);var syncGate=new HealthProbeGate(_=>{Interlocked.Increment(ref syncCount);syncRelease.Task.GetAwaiter().GetResult();return Task.FromResult(true);},TimeSpan.FromMilliseconds(40));
  Check(!await syncGate.CheckAsync().WaitAsync(TimeSpan.FromSeconds(3)) && !await syncGate.CheckAsync() && syncCount==1,"synchronously blocked probe must be quarantined");syncRelease.SetResult(true);
  var callerRelease=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);var caller=new HealthProbeGate(_=>callerRelease.Task,TimeSpan.FromSeconds(2));using var cts=new CancellationTokenSource(40);bool canceled=false;try{await caller.CheckAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(3));}catch(OperationCanceledException){canceled=true;}Check(canceled,"caller cancellation propagation");callerRelease.SetResult(false);
  int pings=0;var pingRelease=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);var shared=new HealthProbeGate(_=>{Interlocked.Increment(ref pings);return pingRelease.Task;},TimeSpan.FromMilliseconds(40));var proc=new NotificationProcessor(new Sink());var dev=Guid.NewGuid();
  using var input1=new MemoryStream(Encoding.ASCII.GetBytes("WEA_PING\n"));using var output1=new MemoryStream();await new LegacyNotificationSession(proc,dev,shared).RunAsync(input1,output1).WaitAsync(TimeSpan.FromSeconds(3));
  using var input2=new MemoryStream(Encoding.ASCII.GetBytes("WEA_PING\n"));using var output2=new MemoryStream();await new LegacyNotificationSession(proc,dev,shared).RunAsync(input2,output2).WaitAsync(TimeSpan.FromSeconds(3));
  Check(output1.Length==0 && output2.Length==0 && pings==1,"timeout must not send PONG or spawn repeated probes across sessions");pingRelease.SetResult(false);
  bool invalid=false;try{_ = new HealthProbeGate(_=>Task.FromResult(true),TimeSpan.Zero);}catch(ArgumentOutOfRangeException){invalid=true;}Check(invalid,"invalid timeout rejected");
  Console.WriteLine($"PASS: {checks} bounded heartbeat checks");
 }
}
