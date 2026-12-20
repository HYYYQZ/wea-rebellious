using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Wea.Core;

static class PairingConfigTlsFixture {
 enum Scenario { Saved, Refused, NoApproval, LostReceipt, WrongReceipt, ChangedSelection, ChangedAfterFrame }
 internal static async Task Run(Action<bool,string> check) {
  check(PairingConfigProbe.ParseStageReply("Result: Bundle[{alreadyConfigured=true, staged=false}]\r\n")
      ==PairingConfigProbe.StageDecision.AlreadyConfigured,"existing config is distinct from failed stage");
  check(PairingConfigProbe.ParseStageReply("Result: Bundle[{alreadyConfigured=true, staged=true, foreground=false}]")
      ==PairingConfigProbe.StageDecision.NotStaged,"contradictory state cannot imply existing or new pairing");
  check(PairingConfigProbe.ParseStageReply("Result: Bundle[{foreground=false, staged=true}]")
      ==PairingConfigProbe.StageDecision.Staged,"cold app should launch only after a successful stage");
  check(PairingConfigProbe.ParseStageReply("Result: Bundle[{staged=true, foreground=true}]")
      ==PairingConfigProbe.StageDecision.AlreadyForeground,"do not relaunch confirmed foreground app");
  check(PairingConfigProbe.ParseStageReply("Result: Bundle[{staged=false, foreground=false}]")
      ==PairingConfigProbe.StageDecision.NotStaged,"busy stage remains non-success");
  check(PairingConfigProbe.ParseStageReply("Result: Bundle[{alreadyConfigured=true, staged=false, staged=false}]")
      ==PairingConfigProbe.StageDecision.NotStaged,"ambiguous duplicated fields fail closed");
  using var host = PairingTlsFixture.MakeFixtureCertificate("wea-fixture.invalid", "1.3.6.1.5.5.7.3.1");
  using var phone = PairingTlsFixture.MakeFixtureCertificate("wea-phone.invalid", "1.3.6.1.5.5.7.3.2");
  foreach (var scenario in Enum.GetValues<Scenario>()) {
   using var listener = new TcpListener(IPAddress.Loopback,0);
   listener.Start();
   using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(8));
   var ct = timer.Token;
   var selection = new DeviceConnectionSelection();
   selection.Update(new[] {
    new AdbDevice { Transport="mock-one", TransportId="11", State="device" },
    new AdbDevice { Transport="mock-two", TransportId="22", State="device" }
   });
   if (!selection.Select("mock-one","11")) throw new InvalidOperationException("Missing mock device");
   long version = selection.Version;
   void ChangeAndReturn() {
    if (!selection.Select("mock-two","22") || !selection.Select("mock-one","11"))
     throw new InvalidOperationException("Missing mock device");
   }
   var server = Task.Run(async () => {
    using var tcp = await listener.AcceptTcpClientAsync(ct);
    using var channel = new SslStream(tcp.GetStream(),false,PairingTlsFixture.Pin(phone));
    await channel.AuthenticateAsServerAsync(new SslServerAuthenticationOptions {
     ServerCertificate = host, ClientCertificateRequired = true, EnabledSslProtocols = SslProtocols.Tls12
    }, ct);
    return await PairingConfigProbe.ExchangeAsync(channel,"11",()=>selection.Version==version,ct);
   },ct);
   using(var tcp = new TcpClient()) {
    await tcp.ConnectAsync(IPAddress.Loopback,((IPEndPoint)listener.LocalEndpoint).Port,ct);
    using var channel = new SslStream(tcp.GetStream(),false,PairingTlsFixture.Pin(host));
    await channel.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
     TargetHost="wea-fixture.invalid", ClientCertificates=new X509CertificateCollection{phone},
     EnabledSslProtocols=SslProtocols.Tls12
    }, ct);
    var ready = new byte[1];
    await channel.ReadExactlyAsync(ready.AsMemory(),ct);
    check(ready[0]==0x53,"new configuration mode is distinct from marker mode");
    if (scenario==Scenario.ChangedSelection) ChangeAndReturn();
    if (scenario==Scenario.NoApproval || scenario==Scenario.ChangedSelection) {
     await channel.WriteAsync(new byte[]{scenario==Scenario.NoApproval?(byte)0x44:(byte)0x41}.AsMemory(),ct);
     check(await channel.ReadAsync(ready.AsMemory(),ct)==0,"no configuration bytes after decline or selection change");
    } else {
     await channel.WriteAsync(new byte[]{0x41}.AsMemory(),ct);
     var header = new byte[4];
     await channel.ReadExactlyAsync(header.AsMemory(),ct);
     int length = BinaryPrimitives.ReadInt32BigEndian(header);
     check(length is >0 and <=4096,"bounded configuration frame");
     var body = new byte[length];
     await channel.ReadExactlyAsync(body.AsMemory(),ct);
     using var json = JsonDocument.Parse(body);
     var value = json.RootElement;
     check(value.GetProperty("deviceId").GetGuid()==PairingConfigProbe.FixtureId &&
           value.GetProperty("brokerPort").GetInt32()==60123 &&
           value.GetProperty("username").GetString()=="fixture" &&
           value.GetProperty("password").GetString()=="synthetic-only","expected synthetic fixture fields cross authenticated TLS");
     if (scenario==Scenario.ChangedAfterFrame) ChangeAndReturn();
     if (scenario!=Scenario.LostReceipt) {
      byte reply = scenario switch { Scenario.Refused=>0x4e,Scenario.WrongReceipt=>0x41,_=>0x59 };
      await channel.WriteAsync(new byte[]{reply}.AsMemory(),ct);
      check(await channel.ReadAsync(ready.AsMemory(),ct)==0,"session ends without another configuration frame");
     }
    }
   }
   var expected = scenario switch {
    Scenario.Saved => PairingConfigProbe.Result.TestSaved,
    Scenario.Refused => PairingConfigProbe.Result.Rejected,
    _ => PairingConfigProbe.Result.Aborted
   };
   check(await server==expected,"fixture outcome is distinct from readiness: "+scenario);
  }
 }
}