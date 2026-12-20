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

// Offline only. The optical channel is simulated as a typed out-of-band value,
// never populated from the TCP/TLS connection. No app or broker is started.
static class PairingInviteFixture {
 sealed record Invitation(byte[] HostFingerprint,byte[] Token);
 internal static async Task Run(Action<bool,string> check){
  using var host=PairingTlsFixture.MakeFixtureCertificate("wea-fixture.invalid","1.3.6.1.5.5.7.3.1");
  using var other=PairingTlsFixture.MakeFixtureCertificate("wea-fixture.invalid","1.3.6.1.5.5.7.3.1");
  byte[] secret=RandomNumberGenerator.GetBytes(32);
  byte[] wrong=RandomNumberGenerator.GetBytes(32);
  try{
   var invite=new Invitation(host.GetCertHash(HashAlgorithmName.SHA256),secret);
   using var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
   using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
   var ct=timeout.Token;
   int port=((IPEndPoint)listener.LocalEndpoint).Port;
   int attempts=0, delivered=0, consumed=0;
   bool accepted;
   (bool Client,bool Server) observed;
   async Task<(bool Client,bool Server)> Probe(X509Certificate2 cert,Invitation input,bool selected,bool expired,bool present=true){
    async Task<bool> Server(){
     using var socket=await listener.AcceptTcpClientAsync(ct);
     using var tls=new SslStream(socket.GetStream());
     try{
      await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions{
       ServerCertificate=cert,EnabledSslProtocols=SslProtocols.Tls12
      },ct);
      byte[] received=new byte[32];
      try{
       await tls.ReadExactlyAsync(received.AsMemory(),ct);
       Interlocked.Increment(ref attempts);
       if(!selected||expired||!CryptographicOperations.FixedTimeEquals(received,secret)
         ||Interlocked.CompareExchange(ref consumed,1,0)!=0)return false;
       await tls.WriteAsync(new byte[]{0x57}.AsMemory(),ct);
       Interlocked.Increment(ref delivered);
       return true;
      }finally{CryptographicOperations.ZeroMemory(received);}
     }catch(AuthenticationException){return false;}catch(IOException){return false;}
    }
    var server=Server();
    bool client=false;
    using(var socket=new TcpClient(AddressFamily.InterNetwork)){
     await socket.ConnectAsync(IPAddress.Loopback,port,ct);
     using var tls=new SslStream(socket.GetStream(),false,(_,certIn,_,errors)=>
      certIn!=null && (errors&~SslPolicyErrors.RemoteCertificateChainErrors)==SslPolicyErrors.None &&
      CryptographicOperations.FixedTimeEquals(certIn.GetCertHash(HashAlgorithmName.SHA256),input.HostFingerprint));
     try{
      await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions{
       TargetHost="wea-fixture.invalid",EnabledSslProtocols=SslProtocols.Tls12
      },ct);
      if(present){
       await tls.WriteAsync(input.Token.AsMemory(),ct);
       var b=new byte[1];
       client=await tls.ReadAsync(b.AsMemory(),ct)==1&&b[0]==0x57&&await tls.ReadAsync(b.AsMemory(),ct)==0;
      }
     }catch(AuthenticationException){}catch(IOException){}
    }
    return(client,await server);
   }
   observed=await Probe(other,invite,true,false);
   check(observed==(false,false)&&attempts==0,"wrong fresh host certificate receives no invitation");
   observed=await Probe(host,invite,true,false,false);
   check(observed==(false,false)&&attempts==0,"TLS peer with no foreground invitation receives nothing");
   observed=await Probe(host,invite with{Token=wrong},true,false);
   check(observed==(false,false)&&attempts==1&&delivered==0,"other invitation is not accepted");
   observed=await Probe(host,invite,false,false);
   check(observed==(false,false)&&attempts==2&&delivered==0,"reject when selection is stale (simulated)");
   observed=await Probe(host,invite,true,true);
   check(observed==(false,false)&&attempts==3&&delivered==0,"reject expired invitation (simulated)");
   observed=await Probe(host,invite,true,false);
   accepted=observed==(true,true);
   check(accepted&&attempts==4&&delivered==1,"fresh host and invitation deliver one marker");
   observed=await Probe(host,invite,true,false);
   check(observed==(false,false)&&attempts==5&&delivered==1,"invitation cannot be redeemed on a second connection");
  }finally{CryptographicOperations.ZeroMemory(secret);CryptographicOperations.ZeroMemory(wrong);}
 }
}
