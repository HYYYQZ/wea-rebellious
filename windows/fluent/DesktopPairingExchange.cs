using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Wea.Core;

namespace Wea.App;

// Short-lived exchange for one selected transport. Payload construction is
// deferred until the selected, pinned phone approves this same TLS session.
internal static class DesktopPairingExchange
{
    internal static bool IsBusy => Volatile.Read(ref running) != null;
    private static readonly SemaphoreSlim Active = new(1, 1);
    private static CancellationTokenSource running;
    internal static bool RequestClose()
    {
        var work = Volatile.Read(ref running);
        if (work == null) return true;
        try { work.Cancel(); } catch (ObjectDisposedException) {}
        return false;
    }

#if WEA_MULTI_DESKTOP_PREVIEW
    internal static Task<FirstPairingDelivery.Result> RunAddDesktop(
        DevicePreparationTarget target, Func<AdbDevice> selected, Func<Guid, byte[]> reserveAndBuild,
        Action<string> report = null) =>
        Run(target, selected, Guid.Empty, null, report: report,
            buildAdditionalPayload: reserveAndBuild ?? throw new ArgumentNullException(nameof(reserveAndBuild)));
#endif
    internal static async Task<FirstPairingDelivery.Result> Run(DevicePreparationTarget target, Func<AdbDevice> selected,
        Guid deviceId, Func<byte[]> buildPayload, bool validation = false, Func<bool> verifyFixture = null, Action<string> report = null, Func<Guid, byte[]> buildAdditionalPayload = null)
    {
        bool addingDesktop = buildAdditionalPayload != null;
#if !WEA_MULTI_DESKTOP_PREVIEW
        if (addingDesktop) return FirstPairingDelivery.Result.NotDelivered;
#endif
        if ((deviceId == Guid.Empty) != addingDesktop || (addingDesktop && validation) || validation != (verifyFixture != null) || !await Active.WaitAsync(0))
            return FirstPairingDelivery.Result.NotDelivered;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        Volatile.Write(ref running, deadline);
        var ct = deadline.Token;
        string phase = "fixture-input", outcome = "rejected";
        int remotePort = 0, localPort = 0;
        bool created = false;
        var result = FirstPairingDelivery.Result.NotDelivered;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            phase = "selection";
            RequireCurrent();
            if (validation)
            {
                phase = "apk-check";
                if (!verifyFixture()) return FirstPairingDelivery.Result.NotDelivered;
            }
            RequireCurrent();
            phase = "loopback";
            listener.Start();
            localPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            phase = "reverse-list";
            var occupied = List();
            for (int i = 0; i < 8 && remotePort == 0; i++)
            {
                int candidate = RandomNumberGenerator.GetInt32(49152, 65536);
                if (!occupied.Any(m => m.LocalEndpoint == "tcp:" + candidate)) remotePort = candidate;
            }
            if (remotePort == 0) return FirstPairingDelivery.Result.NotDelivered;
            phase = "host-certificate";
#if WEA_MULTI_DESKTOP_PREVIEW
            // The provider scopes this named key to the current Windows user.
            using var host = global::Wea.DesktopPairingCertificate.Create(
                global::Wea.DesktopPairingCertificate.ProductIdentity, DateTimeOffset.UtcNow);
#else
            using var host = CreateCertificate();
#endif
            RequireCurrent();
            phase = "reverse-create";
            AdbHostDiscovery.WithTestReverse(s => { AdbHostDiscovery.CreateTestReverse(s, target.TransportId, localPort, remotePort); return true; }, 2500);
            created = true;
            phase = "reverse-check";
            if (!Owns()) return FirstPairingDelivery.Result.NotDelivered;
            RequireCurrent();
            phase = "activity";
            var launch = LaunchCompanion(target.TransportId, validation, addingDesktop);
            if (!Regex.IsMatch(launch, @"(?m)^Status: ok\s*$")) return FirstPairingDelivery.Result.NotDelivered;
            phase = "public-channel";
            TcpClient pipe = null;
            // Only retry while opening the public stream. Never replay an offer or configuration.
            for (int i = 0; i < 15 && pipe == null; i++)
            {
                RequireCurrent();
                try { pipe = await AdbHostDiscovery.ConnectFirstPairingByTransportIdAsync(target.TransportId, 1000, ct, validation: validation, addingDesktop: addingDesktop); }
                catch (InvalidOperationException e) when (e.Message == "ADB companion channel rejected")
                { await Task.Delay(120, ct); }
            }
            if (pipe == null) return FirstPairingDelivery.Result.NotDelivered;
            phase = "bootstrap";
            byte[] pin;
            using (pipe) pin = await FirstPairingBootstrap.ExchangeAsync(pipe.GetStream(), remotePort, host.GetCertHash(HashAlgorithmName.SHA256), ct);
            RequireCurrent();
            phase = "loopback-connect";
            using var phone = await listener.AcceptTcpClientAsync(ct);
            using var tls = new SslStream(phone.GetStream(), false, (_, cert, _, errors) =>
                cert != null && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None &&
                CryptographicOperations.FixedTimeEquals(cert.GetCertHash(HashAlgorithmName.SHA256), pin));
            phase = "tls";
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions {
                ServerCertificate = host, ClientCertificateRequired = true, EnabledSslProtocols = SslProtocols.Tls12
            }, ct);
            phase = "phone-confirmation-and-save";
            result = await FirstPairingDelivery.ExchangeAsync(tls, deviceId, () =>
            {
                if (ct.IsCancellationRequested || !IsSelected()) return false;
                try { CheckTransport(); return Owns(); }
                catch (Exception) { return false; }
            }, buildPayload, ct, buildAdditionalPayload);
            outcome = result.ToString();
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or SocketException or AuthenticationException or InvalidOperationException or TimeoutException or CryptographicException or ArgumentException)
        {
            outcome = error.GetType().Name;
            return FirstPairingDelivery.Result.NotDelivered;
        }
        finally
        {
            listener.Stop();
            try
            {
                if (created)
                {
                    // A stale/replaced device or mapping is never touched.
                    CheckTransport();
                    if (Owns())
                        AdbHostDiscovery.WithTestReverse(s => { AdbHostDiscovery.RemoveTestReverse(s, target.TransportId, remotePort); return true; }, 2500);
                }
            }
            catch (Exception) { /* listener closed; leave ambiguous/nonowned mapping alone */ }
            finally { Volatile.Write(ref running, null); Active.Release(); report?.Invoke(phase + ":" + outcome); }
        }
        return result;

        bool IsSelected()
        {
            var device = selected();
            return device != null && device.Transport == target.Transport && device.TransportId == target.TransportId;
        }
        void CheckTransport() => DeviceInitializationGuard.RequireCurrentConnection(
            AdbHostDiscovery.DiscoverRunningServer(2500), target.Transport, target.TransportId);
        void RequireCurrent()
        {
            ct.ThrowIfCancellationRequested();
            if (!IsSelected()) throw new InvalidOperationException();
            CheckTransport();
        }
        System.Collections.Generic.IList<AdbPortMappingEntry> List() => AdbHostDiscovery.WithTestReverse(
            s => AdbHostDiscovery.QueryTestReverse(s, target.Transport, target.TransportId), 2500);
        bool Owns()
        {
            var current = List();
            return current.Count(m => m.LocalEndpoint == "tcp:" + remotePort) == 1 &&
                current.Any(m => m.LocalEndpoint == "tcp:" + remotePort && m.RemoteEndpoint == "tcp:" + localPort);
        }
    }

    private static string LaunchCompanion(string transportId, bool validation, bool addingDesktop)
    {
#if WEA_FIRST_SETUP_TEST
        if (validation) return AdbHostDiscovery.StartOrdinaryPairingValidation(transportId);
#else
        if (validation) throw new InvalidOperationException("Validation target is unavailable");
#endif
#if WEA_MULTI_DESKTOP_PREVIEW
        if (addingDesktop) return AdbHostDiscovery.StartAddDesktop(transportId);
#endif
        return AdbHostDiscovery.StartOrdinaryPairing(transportId);
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=wea-first-setup", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(3));
        byte[] pfx = created.Export(X509ContentType.Pfx);
        try { return new X509Certificate2(pfx, (string)null, X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }
}
