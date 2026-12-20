using System;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Wea.MqttBus;

internal static class HandoverFixture {
 internal static async Task Serve(string role) {
  if(role is not ("legacy" or "second")) throw new ArgumentException("Unknown fixture role");
  var device=Guid.Parse("6df1e097-2dac-4ddd-9e53-fbcee9011a41");
  Guid tempKey=Guid.NewGuid();
  try {
   using var certificate = role=="legacy" ? null : Wea.DesktopPairingCertificate.Create(tempKey,DateTimeOffset.UtcNow);
   var pin=certificate is null ? null : SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo());
   int port;
   using(var l=new TcpListener(IPAddress.Loopback,0)){l.Start();port=((IPEndPoint)l.LocalEndpoint).Port;}
   var policy=new MqttBusAuthorizationPolicy(new[]{
    new MqttBusCredentialBinding("wea-host",MqttBusPrincipalKind.Host,"fixture-host","fixture-host-"+role),
    new MqttBusCredentialBinding(device.ToString("D"),MqttBusPrincipalKind.Device,"fixture-device","fixture-device-"+role)
   },clipboardDeviceIdentity:device.ToString("D"));
   await using var broker=new LoopbackMqttBrokerHost(port,policy,certificate);
   await broker.StartAsync();
   await using var host=new MqttBusinessBusConnection("fixture-host-client",port,
      credentials:new MqttBusClientCredentials("wea-host","fixture-host","fixture-host-"+role),
      tlsServerSpkiSha256:pin);
   await host.StartAsync();
   for(int t=0;t<40 && host.Status.State!=MqttBusConnectionState.Connected;t++)await Task.Delay(100);
   if(host.Status.State!=MqttBusConnectionState.Connected)throw new InvalidOperationException("Fixture host unavailable");
   Console.WriteLine("ready "+port+" "+(pin==null?"legacy":Convert.ToBase64String(pin)));
   var sender=new MqttSyntheticClipboardSender(host,device){Enabled=true};
   while(await Console.In.ReadLineAsync() is { } line){
    if(line=="stop")break;
    if(line!="send")throw new InvalidOperationException("Unknown fixture command");
    await sender.SendAsync();
    Console.WriteLine("sent");
   }
  } finally {
   var provider=CngProvider.MicrosoftSoftwareKeyStorageProvider;
   var name=Wea.DesktopIdentity.KeyName(tempKey);
   if(CngKey.Exists(name,provider)){using var cleanup=CngKey.Open(name,provider);cleanup.Delete();}
  }
 }
}