using System;using System.IO;using System.Net;using System.Net.Sockets;using System.Text;using System.Threading;using System.Threading.Tasks;using Wea.Core;
static class Tests {
 static int checks;static void Check(bool ok,string message){Interlocked.Increment(ref checks);if(!ok)throw new Exception(message);}
 static async Task<byte[]> Read(Stream s,int size,CancellationToken ct){var b=new byte[size];int pos=0;while(pos<size){int n=await s.ReadAsync(b.AsMemory(pos),ct);if(n==0)throw new EndOfStreamException();pos+=n;}return b;}
 static async Task<string> Request(Stream s,CancellationToken ct){var head=Encoding.ASCII.GetString(await Read(s,4,ct));int n=Convert.ToInt32(head,16);if(n>1024)throw new InvalidDataException();return Encoding.UTF8.GetString(await Read(s,n,ct));}
 static async Task Fixture(string transport) {
  using var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();int port=((IPEndPoint)listener.LocalEndpoint).Port;using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(5));
  var host=Task.Run(async()=>{using var c=await listener.AcceptTcpClientAsync(deadline.Token);using var s=c.GetStream();Check(await Request(s,deadline.Token)=="host:transport:"+transport,"transport request");await s.WriteAsync(Encoding.ASCII.GetBytes("OKAY"),deadline.Token);Check(await Request(s,deadline.Token)=="localabstract:wea-companion-v1","fixed companion request");await s.WriteAsync(Encoding.ASCII.GetBytes("OKAYWEA_PING\n"),deadline.Token);Check(Encoding.ASCII.GetString(await Read(s,9,deadline.Token))=="WEA_PONG\n","raw duplex after negotiation");});
  using var client=await AdbHostDiscovery.ConnectCompanionAsync(transport,3000,deadline.Token,port);using var stream=client.GetStream();
  Check(Encoding.ASCII.GetString(await Read(stream,9,deadline.Token))=="WEA_PING\n","raw ping");await stream.WriteAsync(Encoding.ASCII.GetBytes("WEA_PONG\n"),deadline.Token);await host.WaitAsync(deadline.Token);
 }
 sealed class Duplex : Stream {readonly MemoryStream input;public readonly MemoryStream Output=new MemoryStream();public Duplex(byte[] bytes){input=new MemoryStream(bytes);}public override bool CanRead=>true;public override bool CanSeek=>false;public override bool CanWrite=>true;public override long Length=>throw new NotSupportedException();public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}public override void Flush(){}public override int Read(byte[] b,int o,int n)=>input.Read(b,o,Math.Min(n,1));public override void Write(byte[] b,int o,int n)=>Output.Write(b,o,n);public override long Seek(long o,SeekOrigin so)=>throw new NotSupportedException();public override void SetLength(long n)=>throw new NotSupportedException();}
 static async Task TimeoutFixture(bool cancel,bool secondPhase){
  using var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();int port=((IPEndPoint)listener.LocalEndpoint).Port;using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(5));
  var host=Task.Run(async()=>{using var c=await listener.AcceptTcpClientAsync(deadline.Token);using var s=c.GetStream();Check(await Request(s,deadline.Token)=="host:transport:usb-synthetic","timeout fixture transport");if(secondPhase){await s.WriteAsync(Encoding.ASCII.GetBytes("OKAY"),deadline.Token);Check(await Request(s,deadline.Token)=="localabstract:wea-companion-v1","timeout fixture socket request");}var b=new byte[1];Check(await s.ReadAsync(b.AsMemory(),deadline.Token)==0,"client socket not closed on timeout/cancel");});
  using var caller=new CancellationTokenSource();if(cancel)caller.CancelAfter(180);var watch=System.Diagnostics.Stopwatch.StartNew();bool expected=false;
  try{using var unexpected=await AdbHostDiscovery.ConnectCompanionAsync("usb-synthetic",cancel?2500:180,caller.Token,port);}catch(OperationCanceledException) when(cancel){expected=true;}catch(TimeoutException) when(!cancel){expected=true;}
  Check(expected && watch.Elapsed<TimeSpan.FromSeconds(3),"connection deadline or cancellation");await host.WaitAsync(deadline.Token);
 }
 static async Task ExactTransportFixture(){
  using var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
  int port=((IPEndPoint)listener.LocalEndpoint).Port;
  using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(10));var ct=deadline.Token;
  // Two simulated devices. The first reconnects with the same serial but a new ID.
  async Task Handle(string expectedId, bool active, string marker){
   using var c=await listener.AcceptTcpClientAsync(ct);
   using var s=c.GetStream();
   Check(await Request(s,ct)=="host:transport-id:"+expectedId,"exact transport request; no serial fallback");
   if(!active){
    await s.WriteAsync(Encoding.ASCII.GetBytes("FAIL0004gone"),ct);
    Check(await s.ReadAsync(new byte[1].AsMemory(),ct)==0,"stale selection never opens the companion endpoint");
    return;
   }
   await s.WriteAsync(Encoding.ASCII.GetBytes("OKAY"),ct);
   Check(await Request(s,ct)=="localabstract:wea-companion-v1","fixed endpoint only");
   await s.WriteAsync(Encoding.ASCII.GetBytes("OKAY"+marker),ct);
  }
  async Task Verify(string id,string marker){
   using var c=await AdbHostDiscovery.ConnectCompanionByTransportIdAsync(id,3000,ct,port);
   Check(Encoding.ASCII.GetString(await Read(c.GetStream(),1,ct))==marker,"selected mock device marker");
  }
  var host=Handle("11",true,"A");await Verify("11","A");await host;
  host=Handle("22",true,"B");await Verify("22","B");await host;
  host=Handle("11",false,"");bool rejected=false;
  try{using var unexpected=await AdbHostDiscovery.ConnectCompanionByTransportIdAsync("11",3000,ct,port);}
  catch(InvalidOperationException ex) when(ex.Message=="ADB transport selection rejected"){rejected=true;}
  Check(rejected,"stale transport ID is rejected");await host;
  host=Handle("33",true,"A");await Verify("33","A");await host;
 }
 static async Task BootstrapFixture(){
  using var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
  int port=((IPEndPoint)listener.LocalEndpoint).Port;
  using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(12));var ct=timeout.Token;
  using var key=System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
  using var cert=new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=wea-test",key,System.Security.Cryptography.HashAlgorithmName.SHA256)
   .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddMinutes(2));
  byte[] oldBody=null;
  foreach(string mode in new[]{"valid","replay","oversize","truncated","stale"}){
   var host=Task.Run(async ()=>{
    using var c=await listener.AcceptTcpClientAsync(ct);using var s=c.GetStream();
    Check(await Request(s,ct)=="host:transport-id:9","bootstrap uses exact selected transport");
    if(mode=="stale"){
     await s.WriteAsync(Encoding.ASCII.GetBytes("FAIL0004gone").AsMemory(),ct);
     Check(await s.ReadAsync(new byte[1].AsMemory(),ct)==0,"stale bootstrap has no fallback");
     return;
    }
    await s.WriteAsync(Encoding.ASCII.GetBytes("OKAY").AsMemory(),ct);
    Check(await Request(s,ct)=="localabstract:wea-first-setup-v1","separate fixed pairing endpoint");
    await s.WriteAsync(Encoding.ASCII.GetBytes("OKAY").AsMemory(),ct);
    byte[] request=await Read(s,69,ct);
    Check(request[0]==1&&request[1]==0&&request[2]==66&&request[3]==0xc0&&request[4]==0x01&&request[37]==0x47&&request[68]==0x47,"only the versioned public offer is sent");
    if(mode=="oversize"){await s.WriteAsync(new byte[]{1,4,1}.AsMemory(),ct);return;}
    if(mode=="truncated"){await s.WriteAsync(new byte[]{1,0,4,1}.AsMemory(),ct);return;}
    byte[] body=request[3..];
    byte[] domain=Encoding.ASCII.GetBytes("WEA-FIRST-SETUP-ADB-v1\0");
    byte[] toSign=mode=="replay"?oldBody:body;
    if(mode=="replay")Check(!body.AsSpan(2,32).SequenceEqual(oldBody.AsSpan(2,32)),"fresh offer nonce");
    if(mode=="valid")oldBody=body;
    byte[] transcript=new byte[domain.Length+toSign.Length];domain.CopyTo(transcript,0);toSign.CopyTo(transcript,domain.Length);
    byte[] signature=key.SignData(transcript,System.Security.Cryptography.HashAlgorithmName.SHA256,System.Security.Cryptography.DSASignatureFormat.Rfc3279DerSequence);
    using var reply=new MemoryStream();reply.WriteByte(1);
    foreach(byte[] field in new[]{cert.RawData,signature}){reply.WriteByte((byte)(field.Length>>8));reply.WriteByte((byte)field.Length);reply.Write(field);}
    await s.WriteAsync(reply.ToArray().AsMemory(),ct);
   });
   bool accepted=false;
   try {
    using var client=await AdbHostDiscovery.ConnectFirstPairingByTransportIdAsync("9",2000,ct,port);
    var pin=new byte[32];Array.Fill(pin,(byte)0x47);
    var received=await FirstPairingBootstrap.ExchangeAsync(client.GetStream(),49153,pin,ct);
    accepted=true;
    Check(received.AsSpan().SequenceEqual(cert.GetCertHash(System.Security.Cryptography.HashAlgorithmName.SHA256)),"TLS pin matches the key that proved this offer");
   }catch(InvalidDataException) when(mode=="replay"||mode=="oversize"){}
    catch(EndOfStreamException) when(mode=="truncated"){}
    catch(InvalidOperationException) when(mode=="stale"){}
   Check(accepted==(mode=="valid"),"bootstrap rejects "+mode);
   await host;
  }
 }

 static void Main(string[] args){if(args.Length==3 && args[0]=="--android-probe") PairingJavaFixture.RunAndroid(args[1],args[2],Check).GetAwaiter().GetResult(); else if(args.Length==3 && args[0]=="--selected-device-probe") PairingJavaFixture.RunSelected(args[1],args[2],Check).GetAwaiter().GetResult(); else if(args.Length==1 && args[0]=="--invitation-probe"){PairingInviteFixture.Run(Check).GetAwaiter().GetResult(); Console.WriteLine($"PASS: {checks} offline first-pairing checks");} else if(args.Length==0) Run().GetAwaiter().GetResult(); else throw new ArgumentException("Unexpected fixture arguments");}
 static async Task Run(){DevicePairingDecisionFixture.Run(Check);PairingDeliveryGateFixture.Run(Check);InitialMqttDeliveryFixture.Run(Check);await PairingTlsFixture.Run(Check);await PairingConfigTlsFixture.Run(Check);await PairingJavaFixture.Run(Check);await ExactTransportFixture();await BootstrapFixture();await FirstPairingDeliveryFixture.Run(Check);await Fixture("usb-synthetic");await Fixture("192.0.2.10:5555");await TimeoutFixture(false,false);await TimeoutFixture(true,false);await TimeoutFixture(false,true);await TimeoutFixture(true,true);
  using(var probeListener=new TcpListener(IPAddress.Loopback,0)){probeListener.Start();int probePort=((IPEndPoint)probeListener.LocalEndpoint).Port;using var pre=new CancellationTokenSource();pre.Cancel();bool preCancelled=false;try{using var unexpected=await AdbHostDiscovery.ConnectCompanionAsync("usb-synthetic",200,pre.Token,probePort);}catch(OperationCanceledException){preCancelled=true;}await Task.Delay(50);Check(preCancelled && !probeListener.Pending(),"pre-cancelled operation must not connect");}
  var firstFail=new Duplex(Encoding.ASCII.GetBytes("FAIL0004nope"));bool failed=false;try{AdbHostDiscovery.NegotiateCompanionChannel(firstFail,"usb-synthetic");}catch(InvalidOperationException){failed=true;}Check(failed && !Encoding.ASCII.GetString(firstFail.Output.ToArray()).Contains("localabstract"),"transport failure stops before companion request");
  var sensitiveFail=new Duplex(Encoding.ASCII.GetBytes("FAIL0006SECRET"));string failure="";try{AdbHostDiscovery.NegotiateCompanionChannel(sensitiveFail,"usb-synthetic");}catch(InvalidOperationException ex){failure=ex.Message;}Check(!failure.Contains("SECRET") && failure=="ADB transport selection rejected","server error text must not leak");
  var secondFail=new Duplex(Encoding.ASCII.GetBytes("OKAYFAIL0004nope"));failed=false;try{AdbHostDiscovery.NegotiateCompanionChannel(secondFail,"usb-synthetic");}catch(InvalidOperationException){failed=true;}Check(failed,"companion rejection propagated");
  var invalid=new Duplex(Array.Empty<byte>());failed=false;try{AdbHostDiscovery.NegotiateCompanionChannel(invalid,"bad\ntransport");}catch(ArgumentException){failed=true;}Check(failed && invalid.Output.Length==0,"invalid transport rejected before write");
  var truncated=new Duplex(Encoding.ASCII.GetBytes("OKAYOK"));failed=false;try{AdbHostDiscovery.NegotiateCompanionChannel(truncated,"usb-synthetic");}catch(EndOfStreamException){failed=true;}Check(failed,"truncated ADB status rejected");
  var badStatus=new Duplex(Encoding.ASCII.GetBytes("OKAYNOPE"));failed=false;try{AdbHostDiscovery.NegotiateCompanionChannel(badStatus,"usb-synthetic");}catch(InvalidDataException){failed=true;}Check(failed,"unexpected status rejected");
  Console.WriteLine($"PASS: {checks} isolated ADB companion protocol checks");
 }
}
