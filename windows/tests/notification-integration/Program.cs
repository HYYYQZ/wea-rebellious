using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Wea.Core;
using Wea.Notification;

static class Tests
{
 static int checks;static void Check(bool ok,string message){Interlocked.Increment(ref checks);if(!ok)throw new Exception(message);}
 static async Task<byte[]> ReadExact(Stream s,int n,CancellationToken ct){var b=new byte[n];int i=0;while(i<n){int k=await s.ReadAsync(b.AsMemory(i),ct);if(k==0)throw new EndOfStreamException();i+=k;}return b;}
 static async Task<string> Request(Stream s,CancellationToken ct){var h=Encoding.ASCII.GetString(await ReadExact(s,4,ct));int n=Convert.ToInt32(h,16);if(n>1024)throw new InvalidDataException();return Encoding.UTF8.GetString(await ReadExact(s,n,ct));}
 static async Task<string> Line(Stream s,CancellationToken ct){using var result=new MemoryStream();while(result.Length<128){var b=await ReadExact(s,1,ct);if(b[0]==10)return Encoding.ASCII.GetString(result.ToArray());result.WriteByte(b[0]);}throw new InvalidDataException();}
 static async Task Send(Stream s,byte[] bytes,CancellationToken ct){await s.WriteAsync(bytes,ct);await s.WriteAsync(new byte[]{10},ct);}
 sealed class SyntheticSink:INotificationSink
 {
  public int Count;public bool Accept=true;
  public Task<bool> DeliverAsync(NotificationEvent e,CancellationToken ct){Interlocked.Increment(ref Count);var doc=XDocument.Parse(ToastMarkup.Create(e));Check(doc.Descendants("text").Count()==3&&!doc.Descendants("actions").Any(),"synthetic markup structure");return Task.FromResult(Accept);}
 }
 static byte[] Event(Guid id)=>JsonSerializer.SerializeToUtf8Bytes(new {version=1,type="notification",package="org.example.synthetic",appName="synthetic",title="test <safe>",text="dummy & safe",sensitive=true,eventId=id.ToString("D")});
 static async Task Roundtrip(string transport,bool sinkAvailable)
 {
  using var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();int port=((IPEndPoint)listener.LocalEndpoint).Port;using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(6));var id=Guid.NewGuid();var data=Event(id);var sink=new SyntheticSink{Accept=sinkAvailable};
  var fake=Task.Run(async()=>{using var peer=await listener.AcceptTcpClientAsync(deadline.Token);using var s=peer.GetStream();Check(await Request(s,deadline.Token)=="host:transport:"+transport,"selected transport");await s.WriteAsync(Encoding.ASCII.GetBytes("OKAY"),deadline.Token);Check(await Request(s,deadline.Token)=="localabstract:wea-companion-v1","fixed socket");await s.WriteAsync(Encoding.ASCII.GetBytes("OKAY"),deadline.Token);
   await Send(s,Encoding.ASCII.GetBytes("WEA_PING"),deadline.Token);Check(await Line(s,deadline.Token)=="WEA_PONG","healthy pong");await Send(s,data,deadline.Token);
   Check(await Line(s,deadline.Token)==(sinkAvailable?"accepted":"error:desktop-unavailable"),"delivery response");
   if(sinkAvailable){await Send(s,data,deadline.Token);Check(await Line(s,deadline.Token)=="accepted","duplicate acknowledgment");peer.Client.Shutdown(SocketShutdown.Send);}else{var b=new byte[1];Check(await s.ReadAsync(b.AsMemory(),deadline.Token)==0,"failed sink must close connection");}
  });
  using(var client=await AdbHostDiscovery.ConnectCompanionAsync(transport,3000,deadline.Token,port))using(var stream=client.GetStream())
  {
   // Synthetic GUID below is NOT proof of identity. Production must authenticate
   // both peers before constructing any session; no service calls this fixture.
   var session=new LegacyNotificationSession(new NotificationProcessor(sink),Guid.NewGuid(),new HealthProbeGate(_=>Task.FromResult(true)),TimeSpan.FromSeconds(2),TimeSpan.FromSeconds(2));
   await session.RunAsync(stream,stream,deadline.Token);
  }
  await fake.WaitAsync(deadline.Token);Check(sink.Count==1,"one synthetic delivery only");
 }
 static async Task Reconnect()
 {
  using var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();int port=((IPEndPoint)listener.LocalEndpoint).Port;using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(6));var data=Event(Guid.NewGuid());var sink=new SyntheticSink();var processor=new NotificationProcessor(sink);var gate=new HealthProbeGate(_=>Task.FromResult(true));var device=Guid.NewGuid();
  var fake=Task.Run(async()=>{for(int n=0;n<2;n++){using var peer=await listener.AcceptTcpClientAsync(deadline.Token);using var s=peer.GetStream();Check(await Request(s,deadline.Token)=="host:transport:usb-synthetic","reconnect transport");await s.WriteAsync(Encoding.ASCII.GetBytes("OKAY"),deadline.Token);Check(await Request(s,deadline.Token)=="localabstract:wea-companion-v1","reconnect socket");await s.WriteAsync(Encoding.ASCII.GetBytes("OKAY"),deadline.Token);await Send(s,data,deadline.Token);Check(await Line(s,deadline.Token)=="accepted","reconnect acknowledgment");peer.Client.Shutdown(SocketShutdown.Send);}});
  for(int n=0;n<2;n++){using var client=await AdbHostDiscovery.ConnectCompanionAsync("usb-synthetic",3000,deadline.Token,port);using var stream=client.GetStream();await new LegacyNotificationSession(processor,device,gate,TimeSpan.FromSeconds(2),TimeSpan.FromSeconds(2)).RunAsync(stream,stream,deadline.Token);}
  await fake.WaitAsync(deadline.Token);Check(sink.Count==1,"reconnect duplicate must not deliver twice");
 }
 static async Task Main(){await Roundtrip("usb-synthetic",true);await Roundtrip("192.0.2.10:5555",true);await Roundtrip("usb-synthetic",false);await Reconnect();Console.WriteLine($"PASS: {checks} synthetic bridge integration checks");}
}
