using System.Net;
using System.Net.Sockets;
using System.Text;
using Wea.Notification;

static class SessionDeadlineTests
{
 static int checks;static void Check(bool ok,string name){checks++;if(!ok)throw new Exception(name);}
 sealed class Sink:INotificationSink{public Task<bool> DeliverAsync(NotificationEvent e,CancellationToken t)=>Task.FromResult(true);}
 sealed class Drip:Stream
 {
  bool disposed;public override bool CanRead=>!disposed;public override bool CanSeek=>false;public override bool CanWrite=>false;public override long Length=>throw new NotSupportedException();public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
  public override async ValueTask<int> ReadAsync(Memory<byte> b,CancellationToken token=default){await Task.Delay(25);if(disposed)throw new ObjectDisposedException("synthetic stream");b.Span[0]=(byte)'A';return 1;}
  protected override void Dispose(bool disposing){disposed=true;base.Dispose(disposing);}public override void Flush(){}public override int Read(byte[] b,int o,int c)=>throw new NotSupportedException();public override void Write(byte[] b,int o,int c)=>throw new NotSupportedException();public override long Seek(long o,SeekOrigin so)=>throw new NotSupportedException();public override void SetLength(long n)=>throw new NotSupportedException();
 }
 sealed class SynchronousBlock:Stream
 {
  bool disposed;readonly bool reading;public readonly TaskCompletionSource<bool> Release=new(TaskCreationOptions.RunContinuationsAsynchronously);public SynchronousBlock(bool reading){this.reading=reading;}
  public override bool CanRead=>reading&&!disposed;public override bool CanSeek=>false;public override bool CanWrite=>!reading&&!disposed;public override long Length=>throw new NotSupportedException();public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
  public override ValueTask<int> ReadAsync(Memory<byte> b,CancellationToken token=default){Release.Task.GetAwaiter().GetResult();if(disposed)throw new ObjectDisposedException("synthetic input");return ValueTask.FromResult(0);}
  public override ValueTask WriteAsync(ReadOnlyMemory<byte> b,CancellationToken token=default){Release.Task.GetAwaiter().GetResult();if(disposed)throw new ObjectDisposedException("synthetic output");return ValueTask.CompletedTask;}
  protected override void Dispose(bool disposing){disposed=true;base.Dispose(disposing);}public override void Flush(){}public override int Read(byte[] b,int o,int n)=>throw new NotSupportedException();public override void Write(byte[] b,int o,int n)=>throw new NotSupportedException();public override long Seek(long o,SeekOrigin so)=>throw new NotSupportedException();public override void SetLength(long n)=>throw new NotSupportedException();
 }
 sealed class BlockedOutput:Stream
 {
  bool disposed;public readonly TaskCompletionSource<bool> Release=new(TaskCreationOptions.RunContinuationsAsynchronously);public int Written;
  public override bool CanRead=>false;public override bool CanSeek=>false;public override bool CanWrite=>!disposed;public override long Length=>throw new NotSupportedException();public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
  public override async ValueTask WriteAsync(ReadOnlyMemory<byte> b,CancellationToken token=default){await Release.Task;if(disposed)throw new ObjectDisposedException("synthetic stream");Written+=b.Length;}
  protected override void Dispose(bool disposing){disposed=true;base.Dispose(disposing);}public override void Flush(){}public override int Read(byte[] b,int o,int n)=>throw new NotSupportedException();public override void Write(byte[] b,int o,int n)=>throw new NotSupportedException();public override long Seek(long o,SeekOrigin so)=>throw new NotSupportedException();public override void SetLength(long n)=>throw new NotSupportedException();
 }
 static LegacyNotificationSession Session(TimeSpan? read=null,TimeSpan? write=null)=>new(new NotificationProcessor(new Sink()),Guid.NewGuid(),new HealthProbeGate(_=>Task.FromResult(true)),read,write);
 public static async Task RunAsync()
 {
  using(var input=new Drip())using(var output=new MemoryStream()){bool timed=false;try{await Session(TimeSpan.FromMilliseconds(60)).RunAsync(input,output).WaitAsync(TimeSpan.FromSeconds(3));}catch(TimeoutException){timed=true;}Check(timed&&output.Length==0,"slow trickle must obey total line deadline");}
  using(var input=new MemoryStream(Encoding.ASCII.GetBytes("WEA_PING\n")))using(var output=new BlockedOutput()){bool timed=false;try{await Session(write:TimeSpan.FromMilliseconds(60)).RunAsync(input,output).WaitAsync(TimeSpan.FromSeconds(3));}catch(TimeoutException){timed=true;}Check(timed,"blocked reply must time out");output.Dispose();output.Release.SetResult(true);await Task.Delay(80);Check(output.Written==0,"caller-closed output wrote after timeout");}
  using(var input=new Drip())using(var output=new MemoryStream())using(var cancel=new CancellationTokenSource(40)){bool canceled=false;try{await Session(TimeSpan.FromSeconds(2)).RunAsync(input,output,cancel.Token).WaitAsync(TimeSpan.FromSeconds(3));}catch(OperationCanceledException){canceled=true;}Check(canceled,"caller cancellation must propagate");}
  using(var input=new SynchronousBlock(true))using(var output=new MemoryStream()){bool timed=false;try{await Session(TimeSpan.FromMilliseconds(60)).RunAsync(input,output).WaitAsync(TimeSpan.FromSeconds(3));}catch(TimeoutException){timed=true;}Check(timed,"synchronously blocked read must respect deadline");input.Dispose();input.Release.SetResult(true);}
  using(var input=new MemoryStream(Encoding.ASCII.GetBytes("WEA_PING\n")))using(var output=new SynchronousBlock(false)){bool timed=false;try{await Session(write:TimeSpan.FromMilliseconds(60)).RunAsync(input,output).WaitAsync(TimeSpan.FromSeconds(3));}catch(TimeoutException){timed=true;}Check(timed,"synchronously blocked write must respect deadline");output.Dispose();output.Release.SetResult(true);}
  bool invalid=false;try{_ = Session(TimeSpan.Zero);}catch(ArgumentOutOfRangeException){invalid=true;}Check(invalid,"invalid read deadline");invalid=false;try{_ = Session(write:TimeSpan.FromMinutes(1));}catch(ArgumentOutOfRangeException){invalid=true;}Check(invalid,"invalid write deadline");
  using var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();int port=((IPEndPoint)listener.LocalEndpoint).Port;using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(5));
  var remote=Task.Run(async()=>{using var peer=await listener.AcceptTcpClientAsync(limit.Token);var bytes=new byte[1];return await peer.GetStream().ReadAsync(bytes.AsMemory(),limit.Token);});
  using(var client=new TcpClient()){await client.ConnectAsync(IPAddress.Loopback,port,limit.Token);bool timed=false;using(var stream=client.GetStream()){try{await Session(TimeSpan.FromMilliseconds(70)).RunAsync(stream,stream,limit.Token);}catch(TimeoutException){timed=true;}}Check(timed,"idle local fake socket must time out");}
  Check(await remote.WaitAsync(limit.Token)==0,"caller must close timed-out socket");
  Console.WriteLine($"PASS: {checks} synthetic session deadline checks");
 }
}
