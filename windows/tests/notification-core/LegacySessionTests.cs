using System.Text;
using System.Text.Json;
using Wea.Notification;

static class LegacySessionTests
{
    private static void Check(bool value,string text){if(!value)throw new Exception(text);}
    private sealed class Sink : INotificationSink
    {
        public int Count; public bool Accept=true;
        public Task<bool> DeliverAsync(NotificationEvent value,CancellationToken token){Count++;return Task.FromResult(Accept);}
    }
    private static byte[] Event(Guid id) => JsonSerializer.SerializeToUtf8Bytes(new {version=1,type="notification",package="org.example.synthetic",appName="模拟",title="synthetic",text="test",sensitive=true,eventId=id.ToString("D")});
    private static byte[] Pack(params byte[][] parts){using var stream=new MemoryStream();foreach(var part in parts){stream.Write(part);stream.WriteByte(10);}return stream.ToArray();}
    public static async Task RunAsync()
    {
        var id=Guid.NewGuid();var device=Guid.NewGuid();var data=Event(id);var sink=new Sink();var processor=new NotificationProcessor(sink);
        using var input=new MemoryStream(Pack(Encoding.ASCII.GetBytes("WEA_PING"),data,data,Encoding.ASCII.GetBytes("not-json")));
        using var output=new MemoryStream();var session=new LegacyNotificationSession(processor,device,new HealthProbeGate(_=>Task.FromResult(true)));await session.RunAsync(input,output);
        Check(Encoding.ASCII.GetString(output.ToArray())=="WEA_PONG\naccepted\naccepted\nrejected:invalid-notification\n" && sink.Count==1,"v1 response or dedup mismatch");
        using var heartbeatIn=new MemoryStream(Pack(Encoding.ASCII.GetBytes("WEA_PING"),data));using var heartbeatOut=new MemoryStream();await new LegacyNotificationSession(processor,device,new HealthProbeGate(_=>Task.FromResult(false))).RunAsync(heartbeatIn,heartbeatOut);Check(heartbeatOut.Length==0 && sink.Count==1,"unhealthy sink must not emit pong or process events");
        sink.Accept=false;using var failIn=new MemoryStream(Pack(Event(Guid.NewGuid()),data));using var failOut=new MemoryStream();await new LegacyNotificationSession(processor,device,new HealthProbeGate(_=>Task.FromResult(true))).RunAsync(failIn,failOut);Check(Encoding.ASCII.GetString(failOut.ToArray())=="error:desktop-unavailable\n" && sink.Count==2,"sink failure must not ack and must end session");
        bool truncated=false;try{await new LegacyNotificationSession(processor,device,new HealthProbeGate(_=>Task.FromResult(true))).RunAsync(new MemoryStream(Encoding.ASCII.GetBytes("unfinished")),new MemoryStream());}catch(EndOfStreamException){truncated=true;}Check(truncated,"truncated message accepted");
        bool missing=false;try{_ = new LegacyNotificationSession(processor,Guid.Empty,new HealthProbeGate(_=>Task.FromResult(true)));}catch(ArgumentException){missing=true;}Check(missing,"missing authenticated identity accepted");
        using var cts=new CancellationTokenSource();cts.Cancel();bool cancelled=false;try{await new LegacyNotificationSession(processor,device,new HealthProbeGate(_=>Task.FromResult(true))).RunAsync(new MemoryStream(Pack(data)),new MemoryStream(),cts.Token);}catch(OperationCanceledException){cancelled=true;}Check(cancelled,"cancel not propagated");
        bool reused=false;try{await session.RunAsync(new MemoryStream(),new MemoryStream());}catch(InvalidOperationException){reused=true;}Check(reused,"a session must not be reused for another connection");
        Console.WriteLine("PASS: 7 synthetic v1 session checks");
    }
}
