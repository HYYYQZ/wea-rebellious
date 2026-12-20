using System;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Client;
using Wea.MqttBus;

static int Port() {
 using var l=new TcpListener(IPAddress.Loopback,0); l.Start(); return ((IPEndPoint)l.LocalEndpoint).Port;
}
if(args.Length==2 && args[0]=="--handover"){ await HandoverFixture.Serve(args[1]); return; }
var profile=Guid.NewGuid();
try{
using var key=Wea.DesktopIdentity.OpenOrCreate(profile);
using var cert=Wea.DesktopPairingCertificate.Create(profile,DateTimeOffset.UtcNow);
byte[] pin=SHA256.HashData(key.ExportSubjectPublicKeyInfo());
int port=Port();
var policy=new MqttBusAuthorizationPolicy(new[]{
 new MqttBusCredentialBinding("fixture-host", MqttBusPrincipalKind.Host, "fixture-user", "fixture-only"), new MqttBusCredentialBinding("fixture-device", MqttBusPrincipalKind.Device,"other-fixture","other-fixture-only")
});
var broker=new LoopbackMqttBrokerHost(port,policy,cert);
await broker.StartAsync();
try {
 var factory=new MqttFactory();
 foreach(bool pinned in new[]{true,false}) {
  using var client=factory.CreateMqttClient();
  var options=new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1",port)
   .WithTimeout(TimeSpan.FromSeconds(3)).WithCredentials("fixture-user","fixture-only")
   .WithTlsOptions(tls=>tls.UseTls().WithSslProtocols(SslProtocols.Tls12).WithCertificateValidationHandler(e => {
      if(!pinned || e.Certificate == null)return false;
      using var seen=new X509Certificate2(e.Certificate);
      using var peer=seen.GetECDsaPublicKey();
      return peer!=null && CryptographicOperations.FixedTimeEquals(pin,SHA256.HashData(peer.ExportSubjectPublicKeyInfo()));
   })).Build();
  try {await client.ConnectAsync(options);}
  catch when(!pinned) {}
  if(client.IsConnected!=pinned)throw new InvalidOperationException("Pinned broker behavior mismatch");
  if(client.IsConnected)await client.DisconnectAsync();
 }
 var hostBeforeExpiry = new MqttBusinessBusConnection("fixture-wea-host",port,
    credentials:new MqttBusClientCredentials("fixture-host","fixture-user","fixture-only"),
    tlsServerSpkiSha256:pin);
 await using(hostBeforeExpiry) {
   await hostBeforeExpiry.StartAsync();
   for(int i=0;i<30 && hostBeforeExpiry.Status.State!=MqttBusConnectionState.Connected;i++) await Task.Delay(100);
   if(hostBeforeExpiry.Status.State!=MqttBusConnectionState.Connected)
     throw new InvalidOperationException("Actual WEA managed host could not connect to TLS-only broker");
 }
 using var plain=factory.CreateMqttClient();
 try{await plain.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1",port).WithTimeout(TimeSpan.FromSeconds(2)).Build());}catch{}
 if(plain.IsConnected)throw new InvalidOperationException("TLS broker admitted plaintext");
 Console.WriteLine("PASS TLS MQTT: same socket correct SPKI accepted; mismatched and plaintext rejected");
} finally {await broker.DisposeAsync();}
}finally{
 string name=Wea.DesktopIdentity.KeyName(profile);
 var provider=CngProvider.MicrosoftSoftwareKeyStorageProvider;
 if(CngKey.Exists(name,provider)){using var cleanup=CngKey.Open(name,provider);cleanup.Delete();}
}