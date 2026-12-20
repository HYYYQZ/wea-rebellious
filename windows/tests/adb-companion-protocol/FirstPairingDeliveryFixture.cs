using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Wea.Core;

static class FirstPairingDeliveryFixture
{
    internal static async Task Run(Action<bool,string> check)
    {
        using var host = PairingTlsFixture.MakeFixtureCertificate("wea-fixture.invalid", "1.3.6.1.5.5.7.3.1");
        using var phone = PairingTlsFixture.MakeFixtureCertificate("wea-phone.invalid", "1.3.6.1.5.5.7.3.2");
        Guid id = Guid.Parse("9ee66527-207d-4e16-95d1-31a53207f52d");
        foreach (bool adding in new[]{false,true})
        foreach (var mode in adding ? new[]{"saved","denied","changed","malformed","lost","rejected","conflict"}
            : new[]{"saved","denied","changed","lost","unknown","rejected","conflict"})
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var ct = timeout.Token;
            bool current = true;
            int payloads = 0;
            var server = Task.Run(async () =>
            {
                using var accepted = await listener.AcceptTcpClientAsync(ct);
                using var tls = new SslStream(accepted.GetStream(), false, PairingTlsFixture.Pin(phone));
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    { ServerCertificate = host, ClientCertificateRequired = true, EnabledSslProtocols = SslProtocols.Tls12 }, ct);
                return await FirstPairingDelivery.ExchangeAsync(tls, adding ? Guid.Empty : id, () => Volatile.Read(ref current),
                    () => { payloads++; return MqttPairingPayload.SerializeUtf8(60123, id, "fixture", "synthetic-only"); }, ct, adding ? confirmed => {
                        check(confirmed == id, "payload uses approved phone ID");
                        payloads++;
                        return MqttPairingPayload.SerializeUtf8(60123, confirmed, "fixture", "synthetic-only");
                    } : null);
            });
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct);
            using var peer = new SslStream(client.GetStream(), false, PairingTlsFixture.Pin(host));
            await peer.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
                TargetHost = "wea-fixture.invalid", ClientCertificates = new X509CertificateCollection { phone },
                EnabledSslProtocols = SslProtocols.Tls12
            }, ct);
            var offer = new byte[adding ? 1 : 37];
            await peer.ReadExactlyAsync(offer.AsMemory(), ct);
            check(Encoding.ASCII.GetString(offer) == (adding ? "E" : "S" + id.ToString("D")), "pairing modes have distinct offers");
            if (mode == "changed") Volatile.Write(ref current, false);
            await peer.WriteAsync(new byte[] { mode == "denied" ? (byte)0x4e : (byte)0x41 }.AsMemory(), ct);
            if (adding && mode is not ("denied" or "changed"))
                await peer.WriteAsync(Encoding.ASCII.GetBytes(mode == "malformed" ? new string('0', 36) : id.ToString("D")), ct);
            if (mode is "denied" or "changed" or "malformed")
            {
                check(await peer.ReadAsync(new byte[1].AsMemory(), ct) == 0, "no data when approval or original selection is missing");
                check(await server == FirstPairingDelivery.Result.NotDelivered && payloads == 0, "no payload generated");
                continue;
            }
            var length = new byte[4];
            await peer.ReadExactlyAsync(length.AsMemory(), ct);
            int n = BinaryPrimitives.ReadInt32BigEndian(length);
            check(n is >0 and <=4096, "bounded synthetic config frame");
            var data = new byte[n];
            await peer.ReadExactlyAsync(data.AsMemory(), ct);
            check(Encoding.UTF8.GetString(data) == MqttPairingPayload.Serialize(60123, id, "fixture", "synthetic-only"), "four expected fields");
            if(mode == "lost") peer.Dispose();
            else await peer.WriteAsync(new byte[]{ mode == "saved" ? (byte)0x59 : mode == "rejected" ? (byte)0x4e : mode == "conflict" ? (byte)0x43 : (byte)0x55 }.AsMemory(), ct);
            var expected = mode switch {
                "saved" => FirstPairingDelivery.Result.Saved, "rejected" => FirstPairingDelivery.Result.Rejected,
                "conflict" when adding => FirstPairingDelivery.Result.DesktopConflict,
                _ => FirstPairingDelivery.Result.ReceiptUnknown
            };
            check(await server == expected && payloads == 1, "receipt classified and payload only sent once: "+mode);
        }
    }
}
