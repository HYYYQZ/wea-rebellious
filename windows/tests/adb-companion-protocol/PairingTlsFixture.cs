using System;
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

static class PairingTlsFixture {
 internal static X509Certificate2 MakeFixtureCertificate(string name, string purpose,bool exportable=false){
  using var key=ECDsa.Create(ECCurve.NamedCurves.nistP256);
  var req=new CertificateRequest("CN="+name,key,HashAlgorithmName.SHA256);
  var san=new SubjectAlternativeNameBuilder();
  san.AddDnsName(name);
  req.CertificateExtensions.Add(san.Build());
  req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature,true));
  req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection{new Oid(purpose)},true));
  using var created=req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-2),DateTimeOffset.UtcNow.AddMinutes(15));
  if(!OperatingSystem.IsWindows())return new X509Certificate2(created);
  // Schannel needs a key container. UserKeySet without PersistKeySet gives
  // this fixture a temporary key container, scoped to certificate lifetime.
  byte[] pfx=created.Export(X509ContentType.Pfx);
  try{return new X509Certificate2(pfx,(string)null,X509KeyStorageFlags.UserKeySet|(exportable?X509KeyStorageFlags.Exportable:0));}
  finally{CryptographicOperations.ZeroMemory(pfx);}
 }

 // A priori pins are fixture inputs, not pins learned from this connection.
 internal static RemoteCertificateValidationCallback Pin(X509Certificate2 expected){
  byte[] fingerprint=expected.GetCertHash(HashAlgorithmName.SHA256);
  return (_,remote,_,errors)=>remote!=null
   && (errors&~SslPolicyErrors.RemoteCertificateChainErrors)==SslPolicyErrors.None
   && CryptographicOperations.FixedTimeEquals(remote.GetCertHash(HashAlgorithmName.SHA256),fingerprint);
 }

 internal static async Task Run(Action<bool,string> check){
  using var host=MakeFixtureCertificate("wea-fixture.invalid","1.3.6.1.5.5.7.3.1");
  using var otherHost=MakeFixtureCertificate("wea-fixture.invalid","1.3.6.1.5.5.7.3.1");
  using var phone=MakeFixtureCertificate("wea-phone.invalid","1.3.6.1.5.5.7.3.2");
  using var otherPhone=MakeFixtureCertificate("wea-phone.invalid","1.3.6.1.5.5.7.3.2");
  await Probe(host,host,phone,phone,true,check);
  await Probe(host,otherHost,phone,phone,false,check);
  await Probe(host,host,phone,otherPhone,false,check);
 }

 static async Task Probe(X509Certificate2 host,X509Certificate2 expectedHost,X509Certificate2 phone,X509Certificate2 expectedPhone,bool allowed,Action<bool,string> check){
  using var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
  using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(12));var ct=deadline.Token;
  int port=((IPEndPoint)listener.LocalEndpoint).Port;
  int approvalRead=0,fixtureDelivered=0;
  var server=Task.Run(async()=>{
   try{
    using var socket=await listener.AcceptTcpClientAsync(ct);
    using var tls=new SslStream(socket.GetStream(),false,Pin(expectedPhone));
    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions{
      ServerCertificate=host,ClientCertificateRequired=true,EnabledSslProtocols=SslProtocols.Tls12|SslProtocols.Tls13
    },ct);
    var gate=new PairingDeliveryGate(tls,"11",TimeProvider.System,TimeSpan.FromSeconds(10));
    check(!gate.TryConsume(tls,"11"),"even authenticated TLS requires approval");
    byte[] marker=new byte[1];
    await tls.ReadExactlyAsync(marker.AsMemory(),ct);
    if(marker[0]!=0x41)return false;
    Interlocked.Increment(ref approvalRead);
    if(!gate.ApproveFromPhone(tls,true)||!gate.TryConsume(tls,"11"))return false;
    await tls.WriteAsync(new byte[]{0x57}.AsMemory(),ct);
    check(!gate.TryConsume(tls,"11"),"TLS stream has no second delivery grant");
    return true;
   }catch(AuthenticationException) when(!allowed){return false;}
    catch(IOException) when(!allowed){return false;}
  },ct);
  bool clientOk=false;
  try{
   using var socket=new TcpClient(AddressFamily.InterNetwork);
   await socket.ConnectAsync(IPAddress.Loopback,port,ct);
   using var tls=new SslStream(socket.GetStream(),false,Pin(expectedHost));
   await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions{
     TargetHost="wea-fixture.invalid",ClientCertificates=new X509CertificateCollection{phone},
     EnabledSslProtocols=SslProtocols.Tls12|SslProtocols.Tls13
   },ct);
   await tls.WriteAsync(new byte[]{0x41}.AsMemory(),ct);
   byte[] marker=new byte[1];await tls.ReadExactlyAsync(marker.AsMemory(),ct);
   if(marker[0]==0x57){Interlocked.Increment(ref fixtureDelivered);clientOk=true;}
  }catch(AuthenticationException) when(!allowed){}
   catch(IOException) when(!allowed){} catch(IOException){await server;throw;}
  bool serverOk=await server;
  check(allowed ? serverOk&&clientOk&&approvalRead==1&&fixtureDelivered==1
                : !serverOk&&!clientOk&&approvalRead==0&&fixtureDelivered==0,
        allowed ? "synthetic confirmation and delivery share one TLS session" : "non-matching certificate prevents application-level delivery");
 }
}
