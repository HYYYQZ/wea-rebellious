using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Wea.Core;
using Wea.MqttBus;

namespace Wea.App;

/// <summary>
/// MainWindow-owned authenticated loopback MQTT session shared by independent
/// business modules. It carries synthetic test traffic only.
/// </summary>
internal sealed class MqttPublicBusSession : IAppMetadataProvider, IAsyncDisposable
{
    private const string WindowsClientId = "wea-notification-host";
    private readonly PortMappingManager portMappings;
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim requestGate = new(1, 1);
    private readonly Dictionary<string, List<Subscription>> subscriptions = new(StringComparer.Ordinal);
    private LoopbackMqttBrokerHost broker;
    private MqttBusinessBusConnection connection;
    private MqttBusAuthorizationPolicy authorization;
    private MqttBrokerPortLease portLease;
    private X509Certificate2 brokerCertificate;
    private UsbResumeReverse recoveryReverse;
    private Guid deviceId;
    private string transport;
    private bool disposed;

    private sealed record Subscription(string Topic, Func<MqttBusMessage, CancellationToken, Task> Handler);

    private readonly Func<MqttBusinessBusConnection, Guid, MqttBusMessage, CancellationToken, Task> phoneControl;
    public MqttPublicBusSession(PortMappingManager portMappingManager,
        Func<MqttBusinessBusConnection, Guid, MqttBusMessage, CancellationToken, Task> phoneControl = null)
    {
        portMappings = portMappingManager ?? throw new ArgumentNullException(nameof(portMappingManager));
        this.phoneControl = phoneControl;
    }

    private Task SubscribePhoneControlsAsync(MqttBusinessBusConnection active, Guid identity, CancellationToken ct) =>
        phoneControl is null ? Task.CompletedTask : active.SubscribeAsync($"wea/devices/{identity:D}/desktop-control",
            (message, token) => phoneControl(active, identity, message, token), ct);

    public LoopbackMqttBrokerHost Broker => broker;
    public MqttBusinessBusConnection Connection => connection;
    public Guid DeviceId => deviceId;
    public string Transport => transport;
    public bool HasActiveResources => broker is not null || connection is not null || portLease is not null;
    public bool IsConnected => connection?.Status.State == MqttBusConnectionState.Connected;
    public bool IsConnectedForDevice(Guid identity) => identity != Guid.Empty && deviceId == identity && IsConnected;

    public async Task EnsureStartedAsync(Guid identity, string selectedTransport, CancellationToken cancellationToken = default)
    {
        await requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await EnsureStartedCoreAsync(identity, selectedTransport, cancellationToken).ConfigureAwait(false); }
        finally { requestGate.Release(); }
    }

    private async Task EnsureStartedCoreAsync(Guid identity, string selectedTransport, CancellationToken cancellationToken)
    {
        if (identity == Guid.Empty) throw new ArgumentException("A confirmed device identity is required.", nameof(identity));
        PortMappingDevice.ValidateTransport(selectedTransport);
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool startingSession = false;
        try
        {
            ThrowIfDisposed();
            if (deviceId == identity && StringComparer.Ordinal.Equals(transport, selectedTransport) && connection is not null && !connection.IsDisposed)
            {
                await WaitForStateAsync(connection, MqttBusConnectionState.Connected, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                // Re-check the exact currently confirmed transport and replace a vanished owned reverse.
                RequireActiveMqttReverse(identity, selectedTransport, portLease.Port);
                return;
            }
            if (subscriptions.Count > 0)
                throw new InvalidOperationException("Stop the active notification business module before changing the shared MQTT device session.");

            if (HasActiveResources)
            {
                var stopFailures = await DisposeEndpointsAsync().ConfigureAwait(false);
                if (stopFailures.Count > 0) throw new AggregateException("The previous shared MQTT session could not be fully released.", stopFailures);
                deviceId = Guid.Empty;
                transport = null;
            }

            var discovered = AdbHostDiscovery.DiscoverRunningServer(3000);
            if (!portMappings.TryResolveCurrentTransport(identity, discovered, out string currentTransport) ||
                !StringComparer.Ordinal.Equals(currentTransport, selectedTransport))
                throw new InvalidOperationException("The selected transport no longer matches its session-confirmed #15 device identity.");

            var credentialSnapshot = ProtectedMqttBusCredentialStore.ReadRequired(identity);
            if (!credentialSnapshot.HasDevice(identity)) throw new InvalidOperationException("Protected credentials are not configured for the confirmed device.");

            startingSession = true;
            portLease = portMappings.AcquireMqttBrokerPortLease();
#if WEA_Z2R_TEST
            if (portLease.Port != MqttPortDefaults.WindowsPort) throw new InvalidOperationException("测试 Broker 仅允许使用独立的测试端口。");
#endif
#if WEA_Z2R_TEST
            authorization = new MqttBusAuthorizationPolicy(credentialSnapshot.Bindings, identity.ToString("D"));
#else
            authorization = new MqttBusAuthorizationPolicy(credentialSnapshot.Bindings, passiveClipboardReceiverIdentity: identity.ToString("D"));
#endif
            var preset = GetSessionPreset(identity, portLease.Port);
            brokerCertificate = CreateSessionCertificate(preset);
            broker = new LoopbackMqttBrokerHost(portLease.Port, authorization, brokerCertificate);
            await broker.StartAndRunAfterBindAsync(async startupToken =>
            {
                // Bind the real endpoints and verify the local authenticated client
                // before changing the selected device's shared ADB Reverse mapping.
                connection = new MqttBusinessBusConnection(WindowsClientId, portLease.Port, credentials: credentialSnapshot.CreateHostClient(), tlsServerSpkiSha256: BrokerPin(brokerCertificate));
                await connection.StartAsync(startupToken).ConfigureAwait(false);
                await WaitForStateAsync(connection, MqttBusConnectionState.Connected, TimeSpan.FromSeconds(10), startupToken).ConfigureAwait(false);
                RequireActiveMqttReverse(identity, selectedTransport, portLease.Port);
            }, cancellationToken).ConfigureAwait(false);
            deviceId = identity;
            transport = selectedTransport;
            WatchClipboardSession(connection, authorization);
            await SubscribePhoneControlsAsync(connection, identity, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception startError)
        {
            if (!startingSession) throw;
            var cleanup = await DisposeEndpointsAsync().ConfigureAwait(false);
            deviceId = Guid.Empty;
            transport = null;
            if (cleanup.Count > 0) throw new AggregateException("Authenticated MQTT session startup failed and cleanup was incomplete.", new[] { startError }.Concat(cleanup));
            throw;
        }
        finally { lifecycleGate.Release(); }
    }

#if WEA_Z2R_TEST
    internal async Task SendSyntheticClipboardAsync(Guid selectedDevice, string selectedTransport, CancellationToken cancellationToken = default, bool png = false)
    {
        await requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var active = connection;
            if (active is null || !IsConnectedForDevice(selectedDevice) || !StringComparer.Ordinal.Equals(transport, selectedTransport))
                throw new InvalidOperationException("Selected device session is not current.");
            var devices = AdbHostDiscovery.DiscoverRunningServer(3000);
            if (!portMappings.TryResolveCurrentTransport(selectedDevice, devices, out var confirmed) ||
                !StringComparer.Ordinal.Equals(confirmed, selectedTransport) || !ReferenceEquals(active, connection) || !IsConnectedForDevice(selectedDevice))
                throw new InvalidOperationException("Selected device connection changed.");
            var sender = new MqttSyntheticClipboardSender(active, selectedDevice) { Enabled = true };
            if (png) await sender.SendPngAsync(cancellationToken).ConfigureAwait(false);
            else await sender.SendAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { requestGate.Release(); }
    }
#endif


    // Start on the configured loopback port, but keep the broker and connection
    // private until the paired device replies with its existing MQTT identity.
    internal async Task<MqttNotificationControlProtocol.Status> AuthenticateUsbRecoveryAsync(
        UsbResumeHint hint, AdbDevice candidate, Func<bool> mayRecover, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hint);
        return await AuthenticatePairedRecoveryAsync(hint.ProfileId, candidate,
            () => { var epoch = AdbHostDiscovery.ReadUniqueUsbTransportId(800); return hint.FindCandidate(AdbHostDiscovery.DiscoverRunningServer(800), epoch); },
            mayRecover, cancellationToken).ConfigureAwait(false);
    }

    internal Task<MqttNotificationControlProtocol.Status> AuthenticateNetworkRecoveryAsync(
        Guid identity, AdbDevice candidate, Func<bool> mayRecover, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return AuthenticatePairedRecoveryAsync(identity, candidate,
            () => DeviceConnectionSelection.FindNetworkResumeCandidate(
                AdbHostDiscovery.DiscoverRunningServer(800), candidate.Transport, candidate.TransportId),
            mayRecover, cancellationToken);
    }

    private async Task<MqttNotificationControlProtocol.Status> AuthenticatePairedRecoveryAsync(
        Guid identity, AdbDevice candidate, Func<AdbDevice> resolve, Func<bool> mayRecover, CancellationToken cancellationToken)
    {
        if (identity == Guid.Empty) return null;
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(mayRecover);
        await requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                if (HasActiveResources || subscriptions.Count != 0 || !mayRecover()) return null;
                bool SameTransport()
                {
                    if (!mayRecover()) return false;
                    var fresh = resolve();
                    return fresh != null && fresh.Transport == candidate.Transport &&
                        fresh.TransportId == candidate.TransportId;
                }
                if (!SameTransport() || portMappings.GetBoundDevices().Any(b => b.DeviceId == identity || b.Transport == candidate.Transport))
                    return null;
                var presets = portMappings.GetRules().Where(r => r.DeviceId == identity && r.IsMqttPreset && r.DesiredEnabled).ToArray();
                if (presets.Length != 1) return null;
                var credentials = ProtectedMqttBusCredentialStore.ReadRequired(identity);
                if (!credentials.HasDevice(identity)) return null;

                MqttBrokerPortLease attemptPort = null;
                LoopbackMqttBrokerHost attemptBroker = null;
                X509Certificate2 attemptCertificate = null;
                MqttBusinessBusConnection attemptConnection = null;
                UsbResumeReverse attemptReverse = null;
                try
                {
                    attemptPort = portMappings.AcquireMqttBrokerPortLease();
                    if (attemptPort.Port != presets[0].WindowsPort) return null;
                    var attemptAuthorization = new MqttBusAuthorizationPolicy(credentials.Bindings, passiveClipboardReceiverIdentity: identity.ToString("D"));
                    attemptCertificate = CreateSessionCertificate(presets[0]);
                    attemptBroker = new LoopbackMqttBrokerHost(attemptPort.Port, attemptAuthorization, attemptCertificate);
                    await attemptBroker.StartAndRunAfterBindAsync(async token =>
                    {
                        attemptConnection = new MqttBusinessBusConnection(WindowsClientId, attemptPort.Port, credentials: credentials.CreateHostClient(), tlsServerSpkiSha256: BrokerPin(attemptCertificate));
                        await attemptConnection.StartAsync(token).ConfigureAwait(false);
                        await WaitForStateAsync(attemptConnection, MqttBusConnectionState.Connected, TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
                        if (!SameTransport()) throw new InvalidOperationException("ADB transport changed during recovery.");
                        attemptReverse = UsbResumeReverse.Open(presets[0], attemptPort.Port, candidate);
                    }, cancellationToken).ConfigureAwait(false);

                    bool HostIsReady() => mayRecover() && attemptConnection.Status.State == MqttBusConnectionState.Connected;
                    string commands = $"wea/devices/{identity:D}/commands";
                    // The broker ACL only admits this exact command subscription from this
                    // authenticated device. Subscription is a readiness hint, not a receipt.
                    if (!await PairedStatusRead.WaitForCommandsAsync(HostIsReady, async token =>
                        (await attemptBroker.GetConnectedClientsAsync(token).ConfigureAwait(false))
                            .Any(client => client.SubscribedTopics.Contains(commands, StringComparer.Ordinal)),
                        TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false))
                    {
                        System.Diagnostics.Debug.WriteLine("USB resume: command subscription not ready.");
                        return null;
                    }

                    var phone = await PairedStatusRead.WaitAsync(
                        HostIsReady,
                        async token =>
                        {
                            var response = await PairedStatusRead.RequestWithClockMarginAsync((wireLifetime, waitToken) =>
                                attemptConnection.RequestAsync(commands,
                                    MqttNotificationControlProtocol.EncodeRequest(MqttNotificationControlProtocol.Action.Status),
                                    wireLifetime, identity.ToString("D"), waitToken), token).ConfigureAwait(false);
                            return MqttNotificationControlProtocol.ReadStatus(response, identity);
                        }, state => state.MqttEnabled && state.MqttConnected, cancellationToken).ConfigureAwait(false);
                    if (phone == null)
                    {
                        System.Diagnostics.Debug.WriteLine("USB resume: authenticated status not ready.");
                        return null;
                    }
                    await SubscribePhoneControlsAsync(attemptConnection, identity, cancellationToken).ConfigureAwait(false);
                    if (!SameTransport()) return null;
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!mayRecover()) return null;
                    if (!portMappings.TryConfirmRecoveredDeviceConnection(identity, candidate.Transport, candidate.TransportId))
                        return null;
                    recoveryReverse = attemptReverse; attemptReverse = null;
                    portLease = attemptPort; attemptPort = null;
                    broker = attemptBroker; attemptBroker = null;
                    brokerCertificate = attemptCertificate; attemptCertificate = null;
                    deviceId = identity;
                    transport = candidate.Transport;
                    connection = attemptConnection; attemptConnection = null;
                    authorization = attemptAuthorization;
                    WatchClipboardSession(connection, authorization);
                    return phone;
                }
                finally
                {
                    try { attemptReverse?.Dispose(); }
                    finally
                    {
                        try { if (attemptConnection != null) await attemptConnection.DisposeAsync().ConfigureAwait(false); }
                        finally
                        {
                            try { if (attemptBroker != null) await attemptBroker.DisposeAsync().ConfigureAwait(false); }
                            finally { attemptCertificate?.Dispose(); attemptPort?.Dispose(); }
                        }
                    }
                }
            }
            finally { lifecycleGate.Release(); }
        }
        finally { requestGate.Release(); }
    }
    public async Task SubscribeAsync(string ownerId, Guid identity, string exactTopic,
        Func<MqttBusMessage, CancellationToken, Task> handler, CancellationToken cancellationToken = default)
    {
        if (String.IsNullOrWhiteSpace(ownerId)) throw new ArgumentException("Business owner identity is required.", nameof(ownerId));
        ArgumentNullException.ThrowIfNull(handler);
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (!IsConnectedForDevice(identity)) throw new InvalidOperationException("The shared MQTT session is not connected for this business device.");
            if (!subscriptions.TryGetValue(ownerId, out var owned))
            {
                owned = new List<Subscription>();
                subscriptions.Add(ownerId, owned);
            }
            var subscription = new Subscription(exactTopic, handler);
            owned.Add(subscription);
            try { await connection.SubscribeAsync(exactTopic, handler, cancellationToken).ConfigureAwait(false); }
            catch (Exception subscribeError)
            {
                try { await connection.UnsubscribeAsync(exactTopic, handler, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception cleanupError) { throw new AggregateException("MQTT module subscription failed and its handler cleanup was not confirmed.", subscribeError, cleanupError); }
                owned.Remove(subscription);
                if (owned.Count == 0) subscriptions.Remove(ownerId);
                throw;
            }
        }
        finally { lifecycleGate.Release(); }
    }

    public async Task<IReadOnlyList<Exception>> UnsubscribeOwnerAsync(string ownerId, CancellationToken cancellationToken = default)
    {
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!subscriptions.TryGetValue(ownerId, out var owned) || owned.Count == 0) return Array.Empty<Exception>();
            var failures = new List<Exception>();
            foreach (var item in owned.ToArray())
            {
                if (connection is null || connection.IsDisposed) break;
                try
                {
                    await connection.UnsubscribeAsync(item.Topic, item.Handler, cancellationToken).ConfigureAwait(false);
                    owned.Remove(item);
                }
                catch (Exception error) { failures.Add(error); }
            }
            if (owned.Count == 0) subscriptions.Remove(ownerId);
            return failures;
        }
        finally { lifecycleGate.Release(); }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default) =>
        await StopIfCurrentAsync(() => true, cancellationToken).ConfigureAwait(false);

    internal async Task<bool> StopIfCurrentAsync(Func<bool> stillCurrent, CancellationToken cancellationToken)
    {
        await requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!stillCurrent()) return false;
                if (subscriptions.Count > 0) throw new InvalidOperationException("Stop each MQTT business module before stopping the shared public session.");
                var failures = await DisposeEndpointsAsync().ConfigureAwait(false);
                if (failures.Count > 0) throw new AggregateException("Shared MQTT session cleanup reported failures; unreleased resources remain available for retry.", failures);
                deviceId = Guid.Empty;
                transport = null;
                return true;
            }
            finally { lifecycleGate.Release(); }
        }
        finally { requestGate.Release(); }
    }

    public async Task<IDictionary<string, AppMetadata>> GetAsync(Guid deviceIdentity, IList<string> packages, CancellationToken cancellationToken)
    {
        if (deviceIdentity == Guid.Empty) throw new ArgumentException("A confirmed Android device identity is required.", nameof(deviceIdentity));
        if (packages is null) throw new ArgumentNullException(nameof(packages));
        if (packages.Count > 2000) throw new ArgumentException("The metadata request contains too many packages.", nameof(packages));

        await requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string selectedTransport = ResolveTransport(deviceIdentity);
            await EnsureStartedCoreAsync(deviceIdentity, selectedTransport, cancellationToken).ConfigureAwait(false);

            var metadata = new Dictionary<string, AppMetadata>(StringComparer.Ordinal);
            int successfulBatches = 0;
            foreach (var batch in packages.Distinct(StringComparer.Ordinal).Chunk(32))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var catalog = await QueryCatalogAsync(deviceIdentity, selectedTransport, batch, cancellationToken).ConfigureAwait(false);
                    foreach (var pair in catalog.Metadata) metadata[pair.Key] = pair.Value;
                    successfulBatches++;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    throw new AppMetadataPartialFailureException(metadata, Classify(error), 1, successfulBatches, error);
                }
            }
            return metadata;
        }
        finally { requestGate.Release(); }
    }

    public async Task<AppCatalog> GetLaunchableCandidatesAsync(Guid deviceIdentity, CancellationToken cancellationToken)
    {
        if (deviceIdentity == Guid.Empty) throw new ArgumentException("A confirmed Android device identity is required.", nameof(deviceIdentity));

        await requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string selectedTransport = ResolveTransport(deviceIdentity);
            await EnsureStartedCoreAsync(deviceIdentity, selectedTransport, cancellationToken).ConfigureAwait(false);
            var catalog = await QueryCatalogAsync(deviceIdentity, selectedTransport, null, cancellationToken).ConfigureAwait(false);
            if (catalog.Metadata.Values.Any(value => value?.HasLauncher != true))
                throw new AppMetadataProtocolException("Android candidate catalog contains an unconfirmed launcher classification.");
            return catalog;
        }
        finally { requestGate.Release(); }
    }

    private async Task<AppCatalog> QueryCatalogAsync(Guid identity, string selectedTransport, IReadOnlyCollection<string> packages, CancellationToken cancellationToken)
    {
        var service = connection;
        if (deviceId != identity || !StringComparer.Ordinal.Equals(transport, selectedTransport) || service is null || service.Status.State != MqttBusConnectionState.Connected)
            throw new InvalidOperationException("The authenticated shared MQTT session is not connected for the requested device.");

        var discovered = AdbHostDiscovery.DiscoverRunningServer(3000);
        if (!portMappings.TryResolveCurrentTransport(identity, discovered, out string currentTransport) ||
            !StringComparer.Ordinal.Equals(currentTransport, selectedTransport))
            throw new InvalidOperationException("The selected transport no longer matches its confirmed device identity.");

        byte[] request = MqttAppCatalogProtocol.EncodeRequest(packages);
        string topic = $"wea/devices/{identity:D}/commands";
        var response = await service.RequestAsync(topic, request, TimeSpan.FromSeconds(30), identity.ToString("D"), cancellationToken).ConfigureAwait(false);
        return MqttAppCatalogProtocol.ReadResponse(response, packages);
    }

    private string ResolveTransport(Guid identity)
    {
        var bindings = portMappings.GetBoundDevices().Where(binding => binding.DeviceId == identity).ToArray();
        if (bindings.Length != 1) throw new InvalidOperationException("The device has no unique session-confirmed #15 transport binding.");
        var discovered = AdbHostDiscovery.DiscoverRunningServer(3000);
        if (!portMappings.TryResolveCurrentTransport(identity, discovered, out string current) ||
            !StringComparer.Ordinal.Equals(current, bindings[0].Transport))
            throw new InvalidOperationException("The current ADB transport_id does not match the confirmed #15 device binding.");
        return current;
    }

    private static byte[] BrokerPin(X509Certificate2 cert) => cert is null ? null :
        SHA256.HashData(cert.PublicKey.ExportSubjectPublicKeyInfo());

    private static X509Certificate2 CreateSessionCertificate(PortMappingRule preset)
    {
        if (preset.AndroidPort == MqttPortDefaults.AndroidPort) return null;
        if (preset.AndroidPort != MqttPortDefaults.PairedDesktopAndroidPort)
            throw new InvalidOperationException("Unknown MQTT pairing preset.");
#if WEA_MULTI_DESKTOP_PREVIEW
        return global::Wea.DesktopPairingCertificate.CreateBusiness(DateTimeOffset.UtcNow);
#else
        throw new InvalidOperationException("This build cannot reconnect a newer desktop pairing.");
#endif
    }

    private PortMappingRule GetSessionPreset(Guid identity, int brokerPort)
    {
        var presets = portMappings.GetRules().Where(rule => rule.DeviceId == identity && rule.IsMqttPreset).ToArray();
        if (presets.Length != 1) throw new InvalidOperationException("The selected confirmed device must have exactly one #15 MQTT Reverse preset.");
        var preset = presets[0];
        if (preset.Direction != PortMappingDirection.Reverse || !MqttPortDefaults.IsPresetAndroidPort(preset.AndroidPort) || preset.WindowsPort != brokerPort)
            throw new InvalidOperationException("The selected MQTT Reverse preset does not match the shared Broker port.");
        return preset;
    }

    private void RequireActiveMqttReverse(Guid identity, string selectedTransport, int brokerPort)
    {
        var preset = GetSessionPreset(identity, brokerPort);
        if ((preset.AndroidPort == MqttPortDefaults.PairedDesktopAndroidPort) != (brokerCertificate != null))
            throw new InvalidOperationException("MQTT pairing mode changed; restart the authenticated session.");
        var discovered = AdbHostDiscovery.DiscoverRunningServer(3000);
        var status = portMappings.EnableForConfirmedTransport(preset.Id, identity, selectedTransport, discovered);
        if (status.State != PortMappingActualState.Present)
            throw new InvalidOperationException("The existing #15 MQTT Reverse mapping could not be enabled safely: " + status.Message);
    }

    private async Task<List<Exception>> DisposeEndpointsAsync()
    {
        var failures = new List<Exception>();
        authorization?.SetClipboardDevice(null);
        authorization = null;
        if (connection is not null)
        {
            var current = connection;
            try { await current.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { failures.Add(error); }
            if (current.IsDisposed) connection = null;
        }
        if (broker is not null)
        {
            var current = broker;
            try { await current.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { failures.Add(error); }
            if (current.IsDisposed) broker = null;
        }
        if (connection is null && broker is null && brokerCertificate is not null)
        {
            brokerCertificate.Dispose();
            brokerCertificate = null;
        }
        if (connection is null && broker is null && recoveryReverse is not null)
        {
            recoveryReverse.Dispose();
            recoveryReverse = null;
        }
        if (connection is null && broker is null && portLease is not null)
        {
            portLease.Dispose();
            portLease = null;
        }
        return failures;
    }

    private static void WatchClipboardSession(MqttBusinessBusConnection active, MqttBusAuthorizationPolicy policy)
    {
        active.StatusChanged += (_, state) => { if (state.State != MqttBusConnectionState.Connected) policy.SetClipboardDevice(null); };
        if (active.Status.State != MqttBusConnectionState.Connected) policy.SetClipboardDevice(null);
    }

    internal bool ClipboardEnabledFor(Guid identity) => identity != Guid.Empty && IsConnectedForDevice(identity) && authorization?.ClipboardEnabledFor(identity.ToString("D")) == true;

    internal long? ClipboardPublishingEpoch(Guid identity) => ClipboardEnabledFor(identity) ? authorization?.ClipboardPublishingEpoch(identity.ToString("D")) : null;

    internal void PauseClipboard(Guid identity)
    {
        if (ClipboardEnabledFor(identity)) authorization?.SetClipboardPublishing(identity.ToString("D"), false);
    }

    internal async Task<Guid?> ClipboardSubscriberConnectionAsync(Guid identity, bool passiveOnly = false)
    {
        var currentBroker = broker;
        bool CanObserve() => passiveOnly ? IsConnectedForDevice(identity) : ClipboardEnabledFor(identity);
        if (currentBroker is null || !CanObserve()) return null;
        var text = await currentBroker.GetClipboardSubscriberAsync(identity.ToString("D"), $"wea/clipboard/{identity:D}/to-device/text");
        var png = await currentBroker.GetClipboardSubscriberAsync(identity.ToString("D"), $"wea/clipboard/{identity:D}/to-device/png");
        return ReferenceEquals(currentBroker, broker) && CanObserve() && text is not null && png is not null && text.ConnectionId == png.ConnectionId ? text.ConnectionId : null;
    }

    internal void DisableClipboard() => authorization?.SetClipboardDevice(null);

    internal async Task EnableClipboardAsync(Guid identity, string selectedTransport, Func<bool> stillCurrent, Func<bool> selectionCurrent, CancellationToken cancellationToken = default)
    {
        await requestGate.WaitAsync(cancellationToken);
        try
        {
            var active = connection;
            var policy = authorization;
            var status = active?.Status;
            if (policy is null || status?.State != MqttBusConnectionState.Connected || !stillCurrent() || !IsConnectedForDevice(identity) || !StringComparer.Ordinal.Equals(transport, selectedTransport))
                throw new InvalidOperationException("当前设备的认证会话未就绪。");
            var devices = await Task.Run(() => AdbHostDiscovery.DiscoverRunningServer(3000), cancellationToken);
            if (!portMappings.TryResolveCurrentTransport(identity, devices, out var confirmed) || !StringComparer.Ordinal.Equals(confirmed, selectedTransport) ||
                !stillCurrent() || !ReferenceEquals(active, connection) || !ReferenceEquals(policy, authorization) || active.Status != status)
                throw new InvalidOperationException("设备连接已变化，请重新确认。");
            if (!policy.SetClipboardPublishing(identity.ToString("D"), true))
                policy.SetClipboardDevice(identity.ToString("D"), () => selectionCurrent() && ReferenceEquals(active, connection) && active.Status == status);
            if (!stillCurrent() || !ReferenceEquals(active, connection) || active.Status != status) { policy.SetClipboardDevice(null); throw new InvalidOperationException("会话已变化，请重试。"); }
        }
        finally { requestGate.Release(); }
    }

    internal async Task VerifyClipboardAsync(Guid identity, string selectedTransport, Func<bool> stillCurrent, CancellationToken cancellationToken = default)
    {
        var active = connection;
        var policy = authorization;
        if (active is null || policy is null || !ClipboardPublishingEpoch(identity).HasValue || !stillCurrent() || !StringComparer.Ordinal.Equals(transport, selectedTransport))
            throw new InvalidOperationException("剪贴板连接未启用或设备已变化。");
        var devices = await Task.Run(() => AdbHostDiscovery.DiscoverRunningServer(3000), cancellationToken);
        if (!portMappings.TryResolveCurrentTransport(identity, devices, out var current) || !StringComparer.Ordinal.Equals(current, selectedTransport) ||
            !ReferenceEquals(active, connection) || !ReferenceEquals(policy, authorization) || !stillCurrent() || !ClipboardPublishingEpoch(identity).HasValue)
            throw new InvalidOperationException("设备连接已变化，请重新确认。");
    }

    internal async Task<bool> SendClipboardAsync(Guid identity, string selectedTransport, bool png, byte[] payload, Func<bool> stillCurrent, CancellationToken cancellationToken = default, Func<Task<bool>> subscriberCurrent = null)
    {
        var publishEpoch = ClipboardPublishingEpoch(identity);
        if (!publishEpoch.HasValue) throw new InvalidOperationException("Clipboard sending is paused.");
        await requestGate.WaitAsync(cancellationToken);
        try
        {
            await VerifyClipboardAsync(identity, selectedTransport, stillCurrent, cancellationToken);
            if (subscriberCurrent != null ? !await subscriberCurrent() : await ClipboardSubscriberConnectionAsync(identity) == null) throw new InvalidOperationException("手机订阅已变化。");
            var active = connection;
            return await active.PublishClipboardNowAsync($"wea/clipboard/{identity:D}/to-device/{(png ? "png" : "text")}", payload,
                () => ReferenceEquals(active, connection) && ClipboardPublishingEpoch(identity) == publishEpoch && stillCurrent(), cancellationToken);
        }
        finally { requestGate.Release(); }
    }

    private static AppMetadataFailure Classify(Exception error) => error.GetBaseException() switch
    {
        UnauthorizedAccessException => AppMetadataFailure.Unauthorized,
        TimeoutException => AppMetadataFailure.Timeout,
        AppMetadataProtocolException => AppMetadataFailure.Protocol,
        System.IO.IOException => AppMetadataFailure.Offline,
        _ => AppMetadataFailure.Unexpected
    };

    private static async Task WaitForStateAsync(MqttBusinessBusConnection service, MqttBusConnectionState expected, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (service.Status.State == expected) return;
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        throw new TimeoutException("WEA authenticated MQTT client did not reach " + expected + ".");
    }

    private void ThrowIfDisposed()
    {
        if (disposed) throw new ObjectDisposedException(nameof(MqttPublicBusSession));
    }

    public async ValueTask DisposeAsync()
    {
        await requestGate.WaitAsync().ConfigureAwait(false);
        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            disposed = true;
            var failures = new List<Exception>();
            foreach (string ownerId in subscriptions.Keys.ToArray()) failures.AddRange(await UnsubscribeOwnerCoreAsync(ownerId).ConfigureAwait(false));
            failures.AddRange(await DisposeEndpointsAsync().ConfigureAwait(false));
            if (failures.Count > 0) throw new AggregateException("Shared authenticated MQTT cleanup reported failures.", failures);
            deviceId = Guid.Empty;
            transport = null;
        }
        finally
        {
            lifecycleGate.Release();
            requestGate.Release();
        }
    }

    private async Task<List<Exception>> UnsubscribeOwnerCoreAsync(string ownerId)
    {
        var failures = new List<Exception>();
        if (!subscriptions.TryGetValue(ownerId, out var owned)) return failures;
        foreach (var item in owned.ToArray())
        {
            if (connection is null || connection.IsDisposed) break;
            try
            {
                await connection.UnsubscribeAsync(item.Topic, item.Handler).ConfigureAwait(false);
                owned.Remove(item);
            }
            catch (Exception error) { failures.Add(error); }
        }
        if (owned.Count == 0) subscriptions.Remove(ownerId);
        return failures;
    }
}
