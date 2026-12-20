using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Wea.Core;

static class PairingJavaFixture {
 enum Outcome { Approved, Cancelled, Disconnected, PeerRejected, ConfigSaved, ConfigRejected }

 internal static async Task Run(Action<bool,string> check){
  if(Environment.GetEnvironmentVariable("WEA_RUN_JAVA_PAIRING_FIXTURE")!="1")return;
  var javaHome=Environment.GetEnvironmentVariable("JAVA_HOME")??throw new InvalidOperationException("JAVA_HOME required");
  string java=Path.Combine(javaHome,"bin",OperatingSystem.IsWindows()?"java.exe":"java");
  string source=Path.Combine(AppContext.BaseDirectory,"PairingJssePeer.java");
  using var host=PairingTlsFixture.MakeFixtureCertificate("wea-fixture.invalid","1.3.6.1.5.5.7.3.1");
  using var otherHost=PairingTlsFixture.MakeFixtureCertificate("wea-fixture.invalid","1.3.6.1.5.5.7.3.1");
  using var phone=PairingTlsFixture.MakeFixtureCertificate("wea-phone.invalid","1.3.6.1.5.5.7.3.2",true);
  using var otherPhone=PairingTlsFixture.MakeFixtureCertificate("wea-phone.invalid","1.3.6.1.5.5.7.3.2");
  await Probe(java,source,host,host,phone,phone,Outcome.Approved,check);
  await Probe(java,source,host,host,phone,phone,Outcome.Cancelled,check);
  await Probe(java,source,host,host,phone,phone,Outcome.Disconnected,check);
  await Probe(java,source,host,otherHost,phone,phone,Outcome.PeerRejected,check);
  await Probe(java,source,host,host,phone,otherPhone,Outcome.PeerRejected,check);
  await Probe(java,source,host,host,phone,phone,Outcome.ConfigSaved,check);
  await Probe(java,source,host,host,phone,phone,Outcome.ConfigRejected,check);
 }

 internal static async Task RunAndroid(string fixtureDir,string expected,Action<bool,string> check){
  if(expected!="approve"&&expected!="cancel"&&expected!="background")throw new ArgumentException("Invalid expected action");
  using var host=new X509Certificate2(Path.Combine(fixtureDir,"host.p12"),"wea-fixture",X509KeyStorageFlags.UserKeySet);
  using var phone=new X509Certificate2(Path.Combine(fixtureDir,"phone.p12"),"wea-fixture");
  using var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
  using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(70));
  Console.WriteLine("LISTEN "+((IPEndPoint)listener.LocalEndpoint).Port);
  var outcome=await Receive(listener,host,phone,deadline.Token,check);
  check(outcome==(expected=="approve"?Outcome.Approved:Outcome.Disconnected),"Unexpected Android outcome: "+outcome);
  Console.WriteLine("RESULT "+outcome);
 }

 internal static async Task RunSelected(string encodedPublicKey,string expected,Action<bool,string> check){
  if(expected!="approve"&&expected!="cancel"&&expected!="reject")throw new ArgumentException("Invalid expected action");
  using var key=ECDsa.Create();
  byte[] bytes=Convert.FromBase64String(encodedPublicKey);
  key.ImportSubjectPublicKeyInfo(bytes,out var count);
  if(count!=bytes.Length||key.KeySize!=256)throw new ArgumentException("Invalid selected Android public key");
  using var host=PairingTlsFixture.MakeFixtureCertificate("wea-fixture.invalid","1.3.6.1.5.5.7.3.1");
  using var other=PairingTlsFixture.MakeFixtureCertificate("wea-fixture.invalid","1.3.6.1.5.5.7.3.1");
  using var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
  using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(65));
  Console.WriteLine("LISTEN "+((IPEndPoint)listener.LocalEndpoint).Port);
  Console.WriteLine("HOST "+Convert.ToBase64String(host.RawData));
  Console.WriteLine("OTHER "+Convert.ToBase64String(other.RawData));
  var outcome=await Receive(listener,host,(_,remote,_,errors)=>{
    if(remote==null||(errors&~SslPolicyErrors.RemoteCertificateChainErrors)!=SslPolicyErrors.None)return false;
    using var cert=new X509Certificate2(remote);
    using var peerKey=cert.GetECDsaPublicKey();
    return peerKey!=null&&CryptographicOperations.FixedTimeEquals(peerKey.ExportSubjectPublicKeyInfo(),bytes);
  },deadline.Token,check);
  check(outcome==(expected=="approve"?Outcome.Approved:expected=="cancel"?Outcome.Disconnected:Outcome.PeerRejected),
   "Unexpected selected-device outcome: "+outcome);
  Console.WriteLine("RESULT "+outcome);
 }

 static Task<Outcome> Receive(TcpListener listener,X509Certificate2 host,X509Certificate2 phone,CancellationToken ct,Action<bool,string> check)
  =>Receive(listener,host,PairingTlsFixture.Pin(phone),ct,check);

 static async Task<Outcome> Receive(TcpListener listener,X509Certificate2 host,RemoteCertificateValidationCallback pin,CancellationToken ct,Action<bool,string> check){
  using var socket=await listener.AcceptTcpClientAsync(ct);
  using var tls=new SslStream(socket.GetStream(),false,pin);
  try{
   await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions{
     ServerCertificate=host,ClientCertificateRequired=true,EnabledSslProtocols=SslProtocols.Tls12
   },ct);
  }catch(AuthenticationException){return Outcome.PeerRejected;}
   catch(IOException){return Outcome.PeerRejected;}
  var gate=new PairingDeliveryGate(tls,"fixture-current",TimeProvider.System,TimeSpan.FromSeconds(10));
  check(!gate.TryConsume(tls,"fixture-current"),"cannot deliver to Java peer before decision");
  await tls.WriteAsync(new byte[]{0x52}.AsMemory(),ct);
  byte[] action=new byte[1];
  int count=await tls.ReadAsync(action.AsMemory(),ct);
  if(count==0){gate.Cancel();check(!gate.TryConsume(tls,"fixture-current"),"disconnect revokes delivery");return Outcome.Disconnected;}
  if(action[0]==0x43){
   gate.ApproveFromPhone(tls,false);
   check(!gate.TryConsume(tls,"fixture-current"),"cancellation revokes delivery");
   return Outcome.Cancelled;
  }
  if(action[0]!=0x41||!gate.ApproveFromPhone(tls,true)||!gate.TryConsume(tls,"fixture-current"))
   throw new InvalidOperationException("Invalid fixture response");
  await tls.WriteAsync(new byte[]{0x57}.AsMemory(),ct);
  check(!gate.TryConsume(tls,"fixture-current"),"Java peer cannot receive a second marker");
  return Outcome.Approved;
 }

 static async Task<Outcome> ReceiveConfig(TcpListener listener,X509Certificate2 host,X509Certificate2 phone,CancellationToken ct) {
  using var socket=await listener.AcceptTcpClientAsync(ct);
  using var tls=new SslStream(socket.GetStream(),false,PairingTlsFixture.Pin(phone));
  await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions{
    ServerCertificate=host,ClientCertificateRequired=true,EnabledSslProtocols=SslProtocols.Tls12
  },ct);
  var outcome=await PairingConfigProbe.ExchangeAsync(tls,"jsse-fixture",()=>true,ct);
  return outcome switch {
   PairingConfigProbe.Result.TestSaved=>Outcome.ConfigSaved,
   PairingConfigProbe.Result.Rejected=>Outcome.ConfigRejected,_=>Outcome.Disconnected
  };
 }

 static async Task Probe(string java,string source,X509Certificate2 host,X509Certificate2 trustedHost,X509Certificate2 phone,X509Certificate2 trustedPhone,Outcome expected,Action<bool,string> check){
  using var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
  using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(25));var ct=deadline.Token;
  var psi=new ProcessStartInfo(java){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
  psi.ArgumentList.Add(source);
  psi.ArgumentList.Add(((IPEndPoint)listener.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
  using var process=Process.Start(psi)??throw new InvalidOperationException("Cannot start Java fixture");
  var errors=process.StandardError.ReadToEndAsync(ct);
  bool configMode = expected is Outcome.ConfigSaved or Outcome.ConfigRejected;
  var server=configMode ? ReceiveConfig(listener,host,trustedPhone,ct) : Receive(listener,host,trustedPhone,ct,check);
  try{
   byte[] pfx=phone.Export(X509ContentType.Pfx,"wea-fixture");
   try{await process.StandardInput.WriteLineAsync(Convert.ToBase64String(pfx).AsMemory(),ct);}
   finally{CryptographicOperations.ZeroMemory(pfx);}
   await process.StandardInput.WriteLineAsync(Convert.ToBase64String(trustedHost.RawData).AsMemory(),ct);
   await process.StandardInput.FlushAsync(ct);
   string first=await process.StandardOutput.ReadLineAsync(ct);
   if(expected==Outcome.PeerRejected){
    check(first=="CERTIFICATE_REJECTED","JSSE rejects the incorrect endpoint identity: "+first);
   }else{
    if(first!="READY")throw new InvalidOperationException("Expected JSSE readiness: "+first+" "+await errors);
    string reply=expected switch {
     Outcome.Approved=>"approve",Outcome.Cancelled=>"cancel",
     Outcome.ConfigSaved=>"save-config",Outcome.ConfigRejected=>"refuse-config",_=>"disconnect"
    };
    await process.StandardInput.WriteLineAsync(reply.AsMemory(),ct);
    await process.StandardInput.FlushAsync(ct);
    string result=await process.StandardOutput.ReadLineAsync(ct);
    check(result==(expected switch {
     Outcome.Approved=>"DELIVERED",Outcome.Cancelled=>"CANCELLED",
     Outcome.ConfigSaved=>"CONFIG_SAVED",Outcome.ConfigRejected=>"CONFIG_REFUSED",_=>null
    }),
      "JSSE sees only the expected result for "+expected);
   }
   await process.WaitForExitAsync(ct);
   check(process.ExitCode==0,"Java fixture exit: "+await errors);
   check(await server==expected,".NET observed "+expected);
  }finally{
   if(!process.HasExited)process.Kill();
   deadline.Cancel();
   try{await server;}catch(Exception) when(server.IsCanceled||server.IsFaulted){}
  }
 }
}
