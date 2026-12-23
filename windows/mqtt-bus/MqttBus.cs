using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Extensions.ManagedClient;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using MQTTnet.Packets;
using MQTTnet.Server;

namespace Wea.MqttBus;

public enum MqttBusConnectionState
{
    Stopped,
    Connecting,
    Connected,
    Reconnecting
}

public sealed record MqttBusStatus(MqttBusConnectionState State, long ConnectionEpoch, DateTimeOffset UpdatedAt);

public sealed record MqttBusMessage(string Topic, byte[] Payload, string? CorrelationId, string? ResponseTopic, string? MessageId = null, DateTimeOffset? ExpiresAtUtc = null, string? SourceDeviceId = null)
{
    public bool IsExpired(DateTimeOffset? now = null) => ExpiresAtUtc is { } deadline && deadline <= (now ?? DateTimeOffset.UtcNow);

    public void ThrowIfExpired()
    {
        if (ExpiresAtUtc is null) throw new InvalidOperationException("The MQTT message has no validated expiry deadline.");
        if (IsExpired()) throw new TimeoutException("The MQTT message expired before business execution.");
    }
}

public sealed record MqttBrokerClientSnapshot(string ClientId, IReadOnlyList<string> SubscribedTopics);

public sealed class MqttBusClientCredentials
{
    public MqttBusClientCredentials(string principalId, string userName, string password)
    {
        if (string.IsNullOrWhiteSpace(principalId) || principalId.Length > 128 || principalId.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or ':'))) throw new ArgumentException("A bounded MQTT principal identity is required.", nameof(principalId));
        if (string.IsNullOrWhiteSpace(userName) || userName.Length > 128) throw new ArgumentException("A bounded MQTT user name is required.", nameof(userName));
        if (string.IsNullOrEmpty(password) || password.Length > 512) throw new ArgumentException("A bounded MQTT password is required.", nameof(password));
        PrincipalId = principalId;
        UserName = userName;
        Password = password;
    }

    public string PrincipalId { get; }
    public string UserName { get; }
    public string Password { get; }
    public override string ToString() => "MqttBusClientCredentials([redacted])";
}

public enum MqttBusPrincipalKind { Host, Device }

/// <summary>Identity and role produced only after credential validation.</summary>
public sealed record MqttBusPrincipal(string Identity, MqttBusPrincipalKind Kind);

public sealed record MqttBusPublishAuthorization(string Topic, string? ResponseTopic, string? CorrelationId, bool Retain = false);

/// <summary>
/// Binds a protected credential to an authenticated principal. Topic checks use
/// that session principal; MQTT ClientId and client-supplied properties are not
/// identity evidence. Implementations must not log credentials or payload data.
/// </summary>
public interface IMqttBusAuthorizationPolicy
{
    bool TryAuthenticate(string clientId, string? userName, string? password, out MqttBusPrincipal? principal);
    bool CanPublish(MqttBusPrincipal principal, MqttBusPublishAuthorization publish);
    bool CanSubscribe(MqttBusPrincipal principal, string topicFilter);
}

public sealed class MqttBusCredentialBinding
{
    public MqttBusCredentialBinding(string principalId, MqttBusPrincipalKind kind, string userName, string password)
    {
        if (!MqttBusSourceIdentity.IsValid(principalId)) throw new ArgumentException("A bounded MQTT principal identity is required.", nameof(principalId));
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        if (string.IsNullOrWhiteSpace(userName) || userName.Length > 128) throw new ArgumentException("A bounded MQTT user name is required.", nameof(userName));
        if (string.IsNullOrEmpty(password) || password.Length > 512) throw new ArgumentException("A bounded MQTT password is required.", nameof(password));
        PrincipalId = principalId;
        Kind = kind;
        UserName = userName;
        Password = password;
    }

    public string PrincipalId { get; }
    public MqttBusPrincipalKind Kind { get; }
    public string UserName { get; }
    public string Password { get; }
    public override string ToString() => "MqttBusCredentialBinding([redacted])";
}

/// <summary>
/// Fixed WEA host/device topic rules. Credential bindings must come from a
/// protected source; this policy has no wildcard grants and uses credentials,
/// not MQTT ClientIds, to establish principal identities.
/// </summary>
public sealed class MqttBusAuthorizationPolicy : IMqttBusAuthorizationPolicy
{
    private readonly Dictionary<string, MqttBusCredentialBinding> credentialsByUserName;
    private readonly Dictionary<string, MqttBusPrincipalKind> principals;
    private readonly HashSet<string> deviceIdentities;
    private readonly string hostIdentity;
    private readonly string? passiveClipboardReceiverIdentity;
    private string? clipboardDeviceIdentity;
    private Func<bool>? clipboardCurrent;
    private readonly object clipboardGate = new();
    private long clipboardGeneration;
    private bool clipboardPublishPaused;
    private long clipboardPublishEpoch;

    public MqttBusAuthorizationPolicy(IEnumerable<MqttBusCredentialBinding> credentialBindings, string? clipboardDeviceIdentity = null, string? passiveClipboardReceiverIdentity = null)
    {
        ArgumentNullException.ThrowIfNull(credentialBindings);
        var bindings = credentialBindings.ToArray();
        if (bindings.Length == 0) throw new ArgumentException("At least one host and one device credential are required.", nameof(credentialBindings));
        if (bindings.Any(binding => binding is null)) throw new ArgumentException("Credential bindings cannot contain null entries.", nameof(credentialBindings));
        if (bindings.Count(binding => binding.Kind == MqttBusPrincipalKind.Host) != 1) throw new ArgumentException("Exactly one WEA host credential is required.", nameof(credentialBindings));
        if (!bindings.Any(binding => binding.Kind == MqttBusPrincipalKind.Device)) throw new ArgumentException("At least one device credential is required.", nameof(credentialBindings));
        if (bindings.Select(binding => binding.UserName).Distinct(StringComparer.Ordinal).Count() != bindings.Length) throw new ArgumentException("MQTT user names must be unique.", nameof(credentialBindings));
        if (bindings.Select(binding => binding.PrincipalId).Distinct(StringComparer.Ordinal).Count() != bindings.Length) throw new ArgumentException("MQTT principal identities must be unique.", nameof(credentialBindings));

        credentialsByUserName = bindings.ToDictionary(binding => binding.UserName, StringComparer.Ordinal);
        principals = bindings.ToDictionary(binding => binding.PrincipalId, binding => binding.Kind, StringComparer.Ordinal);
        var host = bindings.Single(binding => binding.Kind == MqttBusPrincipalKind.Host);
        hostIdentity = host.PrincipalId;
        deviceIdentities = bindings.Where(binding => binding.Kind == MqttBusPrincipalKind.Device).Select(binding => binding.PrincipalId).ToHashSet(StringComparer.Ordinal);
        if (clipboardDeviceIdentity is not null && !deviceIdentities.Contains(clipboardDeviceIdentity)) throw new ArgumentException("Clipboard device must be a registered principal.", nameof(clipboardDeviceIdentity));
        if (passiveClipboardReceiverIdentity is not null && !deviceIdentities.Contains(passiveClipboardReceiverIdentity))
            throw new ArgumentException("Clipboard receiver must be a registered principal.", nameof(passiveClipboardReceiverIdentity));
        this.passiveClipboardReceiverIdentity = passiveClipboardReceiverIdentity;
        this.clipboardDeviceIdentity = clipboardDeviceIdentity;
    }

    public void SetClipboardDevice(string? identity, Func<bool>? current = null)
    {
        if (identity is not null && (!deviceIdentities.Contains(identity) || (passiveClipboardReceiverIdentity is not null && !StringComparer.Ordinal.Equals(identity, passiveClipboardReceiverIdentity)))) throw new ArgumentException("Clipboard device must be a registered principal.", nameof(identity));
        lock (clipboardGate) { clipboardDeviceIdentity = identity; clipboardCurrent = current; clipboardGeneration++; clipboardPublishPaused = false; clipboardPublishEpoch++; }
    }


    // Pausing the sender is separate from revoking receiver authorization.
    // Nothing is accepted for publication while paused; the phone's exact
    // subscription survives a deliberate off/on on the same bound session.
    public bool SetClipboardPublishing(string identity, bool enabled)
    {
        lock (clipboardGate)
        {
            if (!StringComparer.Ordinal.Equals(CurrentClipboardDevice(), identity)) return false;
            bool paused = !enabled;
            if (clipboardPublishPaused != paused)
            {
                clipboardPublishPaused = paused;
                clipboardPublishEpoch++;
            }
            return true;
        }
    }

    public long? ClipboardPublishingEpoch(string identity)
    {
        lock (clipboardGate)
            return StringComparer.Ordinal.Equals(CurrentClipboardDevice(), identity) && !clipboardPublishPaused
                ? clipboardPublishEpoch : null;
    }

    internal long ClipboardGeneration { get { lock (clipboardGate) return clipboardGeneration; } }
    internal bool ClipboardSubscriptionIsCurrent(MqttBusPrincipal principal, string topic, long generation)
    {
        lock (clipboardGate)
            return passiveClipboardReceiverIdentity is not null ? generation == long.MinValue && CanSubscribe(principal, topic) :
                generation == clipboardGeneration && CanSubscribe(principal, topic) && generation == clipboardGeneration;
    }
    internal bool TryAuthorizeClipboardSubscription(MqttBusPrincipal principal, string topic, out long generation)
    {
        lock (clipboardGate) { bool allowed = CanSubscribe(principal, topic); generation = passiveClipboardReceiverIdentity is not null ? long.MinValue : clipboardGeneration; return allowed; }
    }

    private string? CurrentClipboardDevice()
    {
        lock (clipboardGate)
        {
            try { if (clipboardCurrent is not null && !clipboardCurrent()) { clipboardDeviceIdentity = null; clipboardCurrent = null; clipboardGeneration++; clipboardPublishPaused = false; clipboardPublishEpoch++; } }
            catch { clipboardDeviceIdentity = null; clipboardCurrent = null; clipboardGeneration++; clipboardPublishPaused = false; clipboardPublishEpoch++; }
            return clipboardDeviceIdentity;
        }
    }
    public bool ClipboardEnabledFor(string identity) => StringComparer.Ordinal.Equals(CurrentClipboardDevice(), identity);

    public bool TryAuthenticate(string clientId, string? userName, string? password, out MqttBusPrincipal? principal)
    {
        principal = null;
        if (string.IsNullOrWhiteSpace(clientId) || clientId.Length > 128 || string.IsNullOrEmpty(userName) || userName.Length > 128 || password is null || password.Length > 512 ||
            !credentialsByUserName.TryGetValue(userName, out var binding)) return false;

        byte[] supplied = Encoding.UTF8.GetBytes(password);
        byte[] expected = Encoding.UTF8.GetBytes(binding.Password);
        try
        {
            if (supplied.Length != expected.Length || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(supplied, expected)) return false;
            principal = new MqttBusPrincipal(binding.PrincipalId, binding.Kind);
            return true;
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(supplied);
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(expected);
        }
    }

    public bool CanPublish(MqttBusPrincipal principal, MqttBusPublishAuthorization publish)
    {
        if (!IsKnownPrincipal(principal) || string.IsNullOrEmpty(publish.Topic)) return false;
        if (IsClipboardTopic(publish.Topic))
        {
            string? selected = CurrentClipboardDevice();
            return selected is not null && ClipboardPublishingEpoch(selected).HasValue && principal.Kind == MqttBusPrincipalKind.Host && !publish.Retain &&
                   publish.ResponseTopic is null && publish.CorrelationId is null && IsClipboardTopicFor(publish.Topic, selected);
        }
        if (publish.ResponseTopic is not null && (string.IsNullOrWhiteSpace(publish.CorrelationId) ||
            !IsReplyTopicFor(publish.ResponseTopic, principal.Identity, publish.CorrelationId))) return false;

        if (TryParseReplyTopic(publish.Topic, publish.CorrelationId, out string replyTarget))
        {
            if (publish.ResponseTopic is not null) return false;
            return principal.Kind == MqttBusPrincipalKind.Host
                ? deviceIdentities.Contains(replyTarget)
                : StringComparer.Ordinal.Equals(replyTarget, hostIdentity);
        }

        if (StringComparer.Ordinal.Equals(publish.Topic, $"wea/devices/{principal.Identity}/desktop-control"))
            return principal.Kind == MqttBusPrincipalKind.Device && !publish.Retain &&
                publish.CorrelationId is { Length: 32 } id && id.All(char.IsAsciiHexDigit) &&
                publish.ResponseTopic == $"wea/bus/replies/{principal.Identity}/{id}";

        if (principal.Kind == MqttBusPrincipalKind.Host)
            return deviceIdentities.Any(device => StringComparer.Ordinal.Equals(publish.Topic, $"wea/devices/{device}/commands"));

        return StringComparer.Ordinal.Equals(publish.Topic, $"wea/devices/{principal.Identity}/notifications") &&
               publish.ResponseTopic is null && publish.CorrelationId is null;
    }

    public bool CanSubscribe(MqttBusPrincipal principal, string topicFilter)
    {
        if (!IsKnownPrincipal(principal) || string.IsNullOrEmpty(topicFilter)) return false;
        if (IsClipboardTopic(topicFilter))
        {
            string? selected = CurrentClipboardDevice();
            if (passiveClipboardReceiverIdentity is not null)
                return principal.Kind == MqttBusPrincipalKind.Device && StringComparer.Ordinal.Equals(principal.Identity, passiveClipboardReceiverIdentity) && IsClipboardTopicFor(topicFilter, passiveClipboardReceiverIdentity);
            return selected is not null && principal.Kind == MqttBusPrincipalKind.Device &&
                   StringComparer.Ordinal.Equals(principal.Identity, selected) && IsClipboardTopicFor(topicFilter, selected);
        }
        if (principal.Kind == MqttBusPrincipalKind.Host)
            return StringComparer.Ordinal.Equals(topicFilter, $"wea/bus/replies/{hostIdentity}/+") ||
                   deviceIdentities.Any(device => StringComparer.Ordinal.Equals(topicFilter, $"wea/devices/{device}/notifications") ||
                       StringComparer.Ordinal.Equals(topicFilter, $"wea/devices/{device}/desktop-control"));

        return StringComparer.Ordinal.Equals(topicFilter, $"wea/devices/{principal.Identity}/commands") ||
               StringComparer.Ordinal.Equals(topicFilter, $"wea/bus/replies/{principal.Identity}/+");
    }

    private bool IsKnownPrincipal(MqttBusPrincipal principal) => principal is not null &&
        principals.TryGetValue(principal.Identity, out var kind) && kind == principal.Kind;

    private static bool IsClipboardTopic(string topic) => topic.StartsWith("wea/clipboard/", StringComparison.Ordinal);
    private static bool IsClipboardTopicFor(string topic, string device) =>
        StringComparer.Ordinal.Equals(topic, $"wea/clipboard/{device}/to-device/text") ||
        StringComparer.Ordinal.Equals(topic, $"wea/clipboard/{device}/to-device/png") ||
        StringComparer.Ordinal.Equals(topic, $"wea/clipboard/{device}/to-device/return-grant");

    private static bool IsReplyTopicFor(string topic, string identity, string correlationId) =>
        StringComparer.Ordinal.Equals(topic, $"wea/bus/replies/{identity}/{correlationId}");

    private static bool TryParseReplyTopic(string topic, string? correlationId, out string target)
    {
        target = string.Empty;
        if (string.IsNullOrWhiteSpace(correlationId) || !topic.StartsWith("wea/bus/replies/", StringComparison.Ordinal)) return false;
        string suffix = "/" + correlationId;
        if (!topic.EndsWith(suffix, StringComparison.Ordinal)) return false;
        string candidate = topic["wea/bus/replies/".Length..^suffix.Length];
        if (!MqttBusSourceIdentity.IsValid(candidate)) return false;
        target = candidate;
        return true;
    }
}

internal static class MqttBusSourceIdentity
{
    public const string PropertyName = "wea-source-device-id";

    public static bool IsValid(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128 &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or ':');
}

/// <summary>
/// Loopback-only embedded MQTT broker for the controlled synthetic prototype.
/// It accepts anonymous clients only when no authorization policy is configured;
/// that mode must not carry production data. An injected policy enables MQTTnet
/// connection validation and per-topic publish/subscribe checks.
/// </summary>
public sealed class LoopbackMqttBrokerHost : IAsyncDisposable
{
    private const string AuthenticatedPrincipalSessionItem = "wea.mqtt.authenticated-principal";
    private readonly object gate = new();
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> subscribedTopics = new(StringComparer.Ordinal);
    private readonly ClipboardSubscriptionEvidence clipboardEvidence = new();
    private readonly IMqttBusAuthorizationPolicy? authorizationPolicy;
    private MqttServer? server;
    private ReverseTextIngress? reverseTextIngress;

    // Preview-only binder. The owning host must explicitly grant the selected peer,
    // use a fresh (non-reused) activation epoch and revoke before releasing selection.
    internal void SetReverseTextIngress(ReverseTextIngress? next) =>
        Interlocked.Exchange(ref reverseTextIngress, next)?.Revoke();
    private MqttBusMonitor? monitor;
    private bool disposed;

    private readonly System.Security.Cryptography.X509Certificates.X509Certificate2? tlsCertificate;
    public LoopbackMqttBrokerHost(int port, IMqttBusAuthorizationPolicy? authorizationPolicy = null,
        System.Security.Cryptography.X509Certificates.X509Certificate2? tlsCertificate = null)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        Port = port;
        this.authorizationPolicy = authorizationPolicy;
        if (tlsCertificate is not null && (authorizationPolicy is null || !tlsCertificate.HasPrivateKey))
            throw new ArgumentException("Pinned desktop TLS requires a private key and MQTT authorization policy.");
        this.tlsCertificate = tlsCertificate;
    }

    public IPAddress BoundAddress => IPAddress.Loopback;
    public IPAddress BoundIPv6Address => IPAddress.IPv6Loopback;
    public int Port { get; }
    public bool IsRunning { get { lock (gate) return server?.IsStarted == true; } }
    public bool IsDisposed { get { lock (gate) return disposed && server is null; } }
    internal bool AttachMonitor(MqttBusMonitor value)
    {
        if (authorizationPolicy is null || !IsRunning) return false;
        return Interlocked.CompareExchange(ref monitor, value, null) is null;
    }
    internal void DetachMonitor(MqttBusMonitor value) => Interlocked.CompareExchange(ref monitor, null, value);

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException(nameof(LoopbackMqttBrokerHost));
                if (server is not null) throw new InvalidOperationException("MQTT broker is already running.");
            }
            var builder = new MqttServerOptionsBuilder();
            if (tlsCertificate is null)
                builder.WithDefaultEndpoint()
                    .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback)
                    .WithDefaultEndpointBoundIPV6Address(IPAddress.IPv6Loopback)
                    .WithDefaultEndpointPort(Port);
            else
                builder.WithoutDefaultEndpoint().WithEncryptedEndpoint()
                    .WithEncryptedEndpointBoundIPAddress(IPAddress.Loopback)
                    .WithEncryptedEndpointBoundIPV6Address(IPAddress.IPv6Loopback)
                    .WithEncryptedEndpointPort(Port)
                    .WithEncryptionCertificate(tlsCertificate)
                    .WithEncryptionSslProtocol(System.Security.Authentication.SslProtocols.Tls12);
            var options = builder.Build();
            var created = new MqttFactory().CreateMqttServer(options);
            created.ValidatingConnectionAsync += args =>
            {
                bool accepted;
                try
                {
                    if (authorizationPolicy is null)
                    {
                        accepted = string.IsNullOrEmpty(args.UserName) && string.IsNullOrEmpty(args.Password);
                    }
                    else
                    {
                        bool authenticated = authorizationPolicy.TryAuthenticate(args.ClientId, args.UserName, args.Password, out var principal);
                        var sessionItems = args.SessionItems;
                        accepted = authenticated && principal is not null && MqttBusSourceIdentity.IsValid(principal.Identity) &&
                                   Enum.IsDefined(principal.Kind) && sessionItems is not null;
                        if (accepted) sessionItems![AuthenticatedPrincipalSessionItem] = principal!;
                    }
                }
                catch (Exception) { accepted = false; }
                if (!accepted)
                {
                    args.ReasonCode = MqttConnectReasonCode.NotAuthorized;
                    args.ReasonString = "MQTT client is not authorized.";
                }
                return Task.CompletedTask;
            };
            created.InterceptingPublishAsync += async args =>
            {
                var reverse = Volatile.Read(ref reverseTextIngress);
                var message = args.ApplicationMessage;
                if (reverse is not null && StringComparer.Ordinal.Equals(message.Topic, ReverseTextIngress.Topic(reverse.Peer.DeviceId)))
                {
                    // A consumed publish never enters MQTT subscriptions, retained state or the monitor.
                    args.ProcessPublish = false;
                    bool accepted = false;
                    try
                    {
                        accepted = !message.Retain && message.QualityOfServiceLevel == MqttQualityOfServiceLevel.AtLeastOnce &&
                            message.ResponseTopic is null && message.CorrelationData is not { Length: > 0 } &&
                            authorizationPolicy is MqttBusAuthorizationPolicy policy &&
                            args.SessionItems is not null && args.SessionItems.Contains(AuthenticatedPrincipalSessionItem) &&
                            args.SessionItems[AuthenticatedPrincipalSessionItem] is MqttBusPrincipal { Kind: MqttBusPrincipalKind.Device } principal &&
                            StringComparer.Ordinal.Equals(principal.Identity, reverse.Peer.DeviceId) &&
                            await reverse.AcceptAsync(message.PayloadSegment, () => ReferenceEquals(reverse, Volatile.Read(ref reverseTextIngress)) &&
                                clipboardEvidence.IsCurrent(args.ClientId, args.SessionItems, reverse.Peer, reverse.Generation, policy));
                    }
                    catch (Exception) { /* Deny on validation or sink failure. */ }
                    args.Response.ReasonCode = accepted ? MqttPubAckReasonCode.Success : MqttPubAckReasonCode.NotAuthorized;
                    return;
                }

                string? sourceDeviceId;
                string monitorSource = "认证客户端";
                if (authorizationPolicy is null)
                {
                    sourceDeviceId = args.ApplicationMessage.Topic.StartsWith("wea/clipboard/", StringComparison.Ordinal)
                        ? null : "synthetic:" + args.ClientId;
                }
                else
                {
                    try
                    {
                        var principal = args.SessionItems is not null && args.SessionItems.Contains(AuthenticatedPrincipalSessionItem)
                            ? args.SessionItems[AuthenticatedPrincipalSessionItem] as MqttBusPrincipal
                            : null;
                        var publish = new MqttBusPublishAuthorization(
                            args.ApplicationMessage.Topic,
                            args.ApplicationMessage.ResponseTopic,
                            args.ApplicationMessage.CorrelationData is { Length: > 0 } bytes ? Encoding.UTF8.GetString(bytes) : null,
                            args.ApplicationMessage.Retain);
                        sourceDeviceId = principal is not null && authorizationPolicy.CanPublish(principal, publish)
                            ? principal.Identity
                            : null;
                        monitorSource = principal?.Kind == MqttBusPrincipalKind.Host ? "本机 WEA" : "已认证设备";
                    }
                    catch (Exception) { sourceDeviceId = null; }
                }
                if (!MqttBusSourceIdentity.IsValid(sourceDeviceId))
                {
                    args.ProcessPublish = false;
                    args.Response.ReasonCode = MqttPubAckReasonCode.NotAuthorized;
                    args.Response.ReasonString = "MQTT publish is not authorized.";
                    return;
                }

                if (message.Topic.StartsWith("wea/clipboard/", StringComparison.Ordinal) &&
                    message.Topic.EndsWith("/to-device/png", StringComparison.Ordinal) &&
                    message.PayloadSegment.Count > MqttBusinessBusConnection.MaximumClipboardPngBytes)
                {
                    args.ProcessPublish = false;
                    args.Response.ReasonCode = MqttPubAckReasonCode.QuotaExceeded;
                    return;
                }
                var properties = args.ApplicationMessage.UserProperties ??= new List<MqttUserProperty>();
                properties.RemoveAll(property => property.Name == MqttBusSourceIdentity.PropertyName);
                properties.Add(new MqttUserProperty(MqttBusSourceIdentity.PropertyName, sourceDeviceId));
                try { if (!args.ApplicationMessage.Topic.StartsWith("wea/clipboard/", StringComparison.Ordinal)) Volatile.Read(ref monitor)?.Capture(monitorSource, args.ApplicationMessage); }
                catch (Exception) { /* Monitoring never affects broker delivery. */ }
                return;
            };
            created.InterceptingSubscriptionAsync += args =>
            {
                if (authorizationPolicy is not null)
                {
                    bool allowed;
                    try
                    {
                        var principal = args.SessionItems is not null && args.SessionItems.Contains(AuthenticatedPrincipalSessionItem)
                            ? args.SessionItems[AuthenticatedPrincipalSessionItem] as MqttBusPrincipal
                            : null;
                        if (principal is not null && authorizationPolicy is MqttBusAuthorizationPolicy clipboardPolicy && args.TopicFilter.Topic.StartsWith("wea/clipboard/", StringComparison.Ordinal))
                        {
                            allowed = clipboardPolicy.TryAuthorizeClipboardSubscription(principal, args.TopicFilter.Topic, out var generation);
                            if (allowed) clipboardEvidence.Prepare(args.ClientId, args.SessionItems, args.TopicFilter.Topic, generation);
                        }
                        else allowed = principal is not null && authorizationPolicy.CanSubscribe(principal, args.TopicFilter.Topic);
                    }
                    catch (Exception) { allowed = false; }
                    if (!allowed)
                    {
                        args.ProcessSubscription = false;
                        args.Response.ReasonCode = MqttSubscribeReasonCode.NotAuthorized;
                        args.Response.ReasonString = "MQTT subscription is not authorized.";
                    }
                }
                return Task.CompletedTask;
            };
            created.ClientConnectedAsync += args =>
            {
                subscribedTopics[args.ClientId] = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
                var principal = args.SessionItems is not null && args.SessionItems.Contains(AuthenticatedPrincipalSessionItem)
                    ? args.SessionItems[AuthenticatedPrincipalSessionItem] as MqttBusPrincipal : null;
                clipboardEvidence.Connected(args.ClientId, args.Endpoint, args.SessionItems, principal);
                return Task.CompletedTask;
            };
            created.ClientDisconnectedAsync += args =>
            {
                subscribedTopics.TryRemove(args.ClientId, out _);
                clipboardEvidence.Disconnected(args.ClientId, args.SessionItems);
                return Task.CompletedTask;
            };
            created.ClientSubscribedTopicAsync += args =>
            {
                subscribedTopics.GetOrAdd(args.ClientId, _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal))[args.TopicFilter.Topic] = 0;
                clipboardEvidence.Subscription(args.ClientId, args.SessionItems, args.TopicFilter.Topic, true);
                return Task.CompletedTask;
            };
            created.ClientUnsubscribedTopicAsync += args =>
            {
                if (subscribedTopics.TryGetValue(args.ClientId, out var topics)) topics.TryRemove(args.TopicFilter, out _);
                clipboardEvidence.Subscription(args.ClientId, args.SessionItems, args.TopicFilter, false);
                return Task.CompletedTask;
            };

            lock (gate) server = created;
            try { await created.StartAsync().ConfigureAwait(false); }
            catch (Exception startError)
            {
                var cleanupFailures = await StopAndDisposeServerAsync(created).ConfigureAwait(false);
                if (cleanupFailures.Count > 0) throw new AggregateException("MQTT broker startup and cleanup both failed.", new[] { startError }.Concat(cleanupFailures));
                throw;
            }
        }
        finally { lifecycleGate.Release(); }
    }

    /// <summary>
    /// Starts both loopback listeners before running work that depends on the
    /// Broker endpoint being available, such as enabling its ADB Reverse rule.
    /// The caller remains responsible for disposing the Broker if the callback
    /// fails.
    /// </summary>
    public async Task StartAndRunAfterBindAsync(Func<CancellationToken, Task> afterBind, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(afterBind);
        await StartAsync(cancellationToken).ConfigureAwait(false);
        await afterBind(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<MqttBrokerClientSnapshot>> GetConnectedClientsAsync(CancellationToken cancellationToken = default)
    {
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            MqttServer current;
            lock (gate) current = server ?? throw new InvalidOperationException("MQTT broker is not running.");
            var clients = await current.GetClientsAsync().ConfigureAwait(false);
            return clients.Select(client => new MqttBrokerClientSnapshot(
                client.Id,
                subscribedTopics.TryGetValue(client.Id, out var topics)
                    ? topics.Keys.OrderBy(topic => topic, StringComparer.Ordinal).ToArray()
                    : Array.Empty<string>()))
                .OrderBy(client => client.ClientId, StringComparer.Ordinal)
                .ToArray();
        }
        finally { lifecycleGate.Release(); }
    }

    // Arms exactly one foreground send. No device or OS access here; the caller
    // owns consent and must revalidate its UI/session before applying the text.
    public async Task<IDisposable> OfferReverseTextAsync(MqttBusinessBusConnection host, Guid device,
        Func<Guid, string, Task<bool>> receive, CancellationToken cancellationToken = default, Guid? expectedPeer = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(receive);
        if (device == Guid.Empty || authorizationPolicy is not MqttBusAuthorizationPolicy policy)
            throw new InvalidOperationException("No authenticated clipboard target.");
        string id = device.ToString("D");
        long generation = policy.ClipboardGeneration;
        long? sendEpoch = policy.ClipboardPublishingEpoch(id);
        var peer = await GetClipboardSubscriberAsync(id, $"wea/clipboard/{id}/to-device/text", cancellationToken).ConfigureAwait(false);
        var recipient = await GetClipboardSubscriberAsync(id, $"wea/clipboard/{id}/to-device/return-grant", cancellationToken).ConfigureAwait(false);
        bool Current() => sendEpoch.HasValue && policy.ClipboardPublishingEpoch(id) == sendEpoch &&
            policy.ClipboardGeneration == generation && !cancellationToken.IsCancellationRequested;
        if (!Current() || peer is null || recipient is null || peer.ConnectionId != recipient.ConnectionId || (expectedPeer.HasValue && peer.ConnectionId != expectedPeer.Value))
            throw new InvalidOperationException("The selected clipboard connection is not ready.");

        var grant = Guid.NewGuid();
        int used = 0;
        var ingress = new ReverseTextIngress(peer, grant, generation, async text =>
            Interlocked.Exchange(ref used, 1) == 0 && Current() && await receive(grant, text).ConfigureAwait(false));
        SetReverseTextIngress(ingress);
        var lease = new ReverseTextOffer(this, ingress);
        try
        {
            var bytes = new byte[16];
            grant.TryWriteBytes(bytes, bigEndian: true, out _);
            if (!await host.PublishClipboardNowAsync(recipient.Topic, bytes,
                () => Current() && ReferenceEquals(Volatile.Read(ref reverseTextIngress), ingress), cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("The grant receiver is unavailable.");
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private sealed class ReverseTextOffer(LoopbackMqttBrokerHost broker, ReverseTextIngress ingress) : IDisposable
    {
        public void Dispose()
        {
            Interlocked.CompareExchange(ref broker.reverseTextIngress, null, ingress);
            ingress.Revoke();
        }
    }


    public async Task<ClipboardSubscriptionReceipt?> GetClipboardSubscriberAsync(string deviceId, string topic, CancellationToken cancellationToken = default)
    {
        if (authorizationPolicy is not MqttBusAuthorizationPolicy clipboardPolicy || !MqttBusSourceIdentity.IsValid(deviceId) ||
            !(StringComparer.Ordinal.Equals(topic, $"wea/clipboard/{deviceId}/to-device/text") || StringComparer.Ordinal.Equals(topic, $"wea/clipboard/{deviceId}/to-device/png") || StringComparer.Ordinal.Equals(topic, $"wea/clipboard/{deviceId}/to-device/return-grant"))) return null;
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            MqttServer current;
            lock (gate) current = server ?? throw new InvalidOperationException("MQTT broker is not running.");
            var candidates = (await current.GetClientsAsync().ConfigureAwait(false))
                .Select(client => clipboardEvidence.Find(client.Id, client.Endpoint, client.Session.Items, deviceId, topic, clipboardPolicy))
                .Where(receipt => receipt is not null).ToArray();
            return candidates.Length == 1 ? candidates[0] : null;
        }
        finally { lifecycleGate.Release(); }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally { lifecycleGate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (gate) disposed = true;
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally { lifecycleGate.Release(); }
    }

    private async Task StopCoreAsync()
    {
        MqttServer? current;
        lock (gate) current = server;
        if (current is null) return;
        var failures = await StopAndDisposeServerAsync(current).ConfigureAwait(false);
        if (failures.Count > 0) throw new AggregateException("MQTT broker stop or dispose failed.", failures);
    }

    private async Task<IReadOnlyList<Exception>> StopAndDisposeServerAsync(MqttServer current)
    {
        var failures = new List<Exception>(2);
        try { await current.StopAsync(new MqttServerStopOptions()).ConfigureAwait(false); }
        catch (Exception error) { failures.Add(new InvalidOperationException("MQTT broker stop failed.", error)); }
        bool disposedSuccessfully = false;
        try { current.Dispose(); disposedSuccessfully = true; }
        catch (Exception error) { failures.Add(new InvalidOperationException("MQTT broker dispose failed.", error)); }
        if (disposedSuccessfully)
        {
            lock (gate) if (ReferenceEquals(server, current)) server = null;
            subscribedTopics.Clear();
            SetReverseTextIngress(null);
            clipboardEvidence.Clear();
        }
        return failures;
    }
}

internal static class MqttBusResourceCleanup
{
    internal sealed record Result(bool ResourceReleased, IReadOnlyList<Exception> Failures);

    public static async Task<Result> StopAndDisposeAsync(string resourceName, Func<Task> stop, Func<Task> dispose, Func<bool> isDisposed)
    {
        ArgumentNullException.ThrowIfNull(stop);
        ArgumentNullException.ThrowIfNull(dispose);
        ArgumentNullException.ThrowIfNull(isDisposed);
        var failures = new List<Exception>(2);
        try { await stop().ConfigureAwait(false); }
        catch (Exception error) { failures.Add(new InvalidOperationException(resourceName + " stop failed.", error)); }
        try { await dispose().ConfigureAwait(false); }
        catch (Exception error) { failures.Add(new InvalidOperationException(resourceName + " dispose failed.", error)); }
        bool resourceReleased;
        try { resourceReleased = isDisposed(); }
        catch (Exception error) { failures.Add(new InvalidOperationException(resourceName + " final state could not be confirmed.", error)); resourceReleased = false; }
        if (!resourceReleased && failures.Count == 0)
            failures.Add(new InvalidOperationException(resourceName + " disposal completed without confirming resource release."));
        return new Result(resourceReleased, failures);
    }
}

internal sealed class MqttBusMessageDeduplicator
{
    private const int MaximumEntries = 4096;
    private readonly object gate = new();
    private readonly Dictionary<string, DateTimeOffset> accepted = new(StringComparer.Ordinal);

    public bool TryAccept(string deviceIdentity, string? messageId, DateTimeOffset expiresAtUtc, DateTimeOffset now)
    {
        if (expiresAtUtc <= now) return false;
        if (string.IsNullOrWhiteSpace(messageId)) return true;
        string scope = deviceIdentity + "\0" + messageId;
        lock (gate)
        {
            foreach (var stale in accepted.Where(item => item.Value <= now).Select(item => item.Key).ToArray()) accepted.Remove(stale);
            if (accepted.ContainsKey(scope)) return false;
            if (accepted.Count >= MaximumEntries) return false;
            accepted.Add(scope, expiresAtUtc);
            return true;
        }
    }
}

/// <summary>
/// One managed MQTT 5 connection shared by independent business handlers.
/// MQTTnet owns protocol, keepalive, QoS and reconnect; this layer only routes
/// exact-topic handlers and MQTT 5 response-topic/correlation-data requests.
/// </summary>
public sealed class MqttBusinessBusConnection : IAsyncDisposable
{
    private const int MaximumPayloadBytes = 1024 * 1024;
    internal const int MaximumClipboardPngBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan MaximumMessageLifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ClockSkewTolerance = TimeSpan.FromSeconds(5);
    private const string MessageIdProperty = "wea-message-id";
    private const string ExpiresAtProperty = "wea-expires-at-utc-ms";
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(1);
    private readonly IManagedMqttClient client;
    private readonly SemaphoreSlim subscriptionGate = new(1, 1);
    private readonly object handlersGate = new();
    private readonly Dictionary<string, List<Func<MqttBusMessage, CancellationToken, Task>>> handlers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingRequest> pendingRequests = new(StringComparer.Ordinal);
    private readonly MqttBusMessageDeduplicator deliveredMessages = new();
    private readonly CancellationTokenSource shutdown = new();
    private readonly string responseRoot;
    private int started;
    private int stopping;
    private int disposed;
    private readonly object disposeGate = new();
    private Task? disposeTask;
    private readonly bool allowLegacySyntheticMessages;
    private readonly MqttBusClientCredentials? credentials;
    private MqttBusStatus status = new(MqttBusConnectionState.Stopped, 0, DateTimeOffset.UtcNow);

    private sealed class PendingRequest
    {
        public PendingRequest(string? expectedSourceDeviceId)
        {
            ExpectedSourceDeviceId = expectedSourceDeviceId;
        }

        public string? ExpectedSourceDeviceId { get; }
        public TaskCompletionSource<MqttBusMessage> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly byte[]? brokerSpkiPin;
    public MqttBusinessBusConnection(string clientId, int port, string host = "127.0.0.1", bool allowLegacySyntheticMessages = false, MqttBusClientCredentials? credentials = null, byte[]? tlsServerSpkiSha256 = null)
    {
        if (string.IsNullOrWhiteSpace(clientId) || clientId.Length > 128 || clientId.Any(character => !((character >= 'a' && character <= 'z') || (character >= 'A' && character <= 'Z') || (character >= '0' && character <= '9') || character is '-' or '_' or '.'))) throw new ArgumentException("A bounded MQTT-safe client ID is required.", nameof(clientId));
        if (!IPAddress.TryParse(host, out var address) || !IPAddress.IsLoopback(address)) throw new ArgumentException("The prototype MQTT client is loopback-only.", nameof(host));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));

        brokerSpkiPin = tlsServerSpkiSha256?.ToArray();
        if (brokerSpkiPin is not null && (brokerSpkiPin.Length != 32 || credentials is null))
            throw new ArgumentException("Pinned TLS requires SHA-256 and an authenticated client.");
        ClientId = clientId;
        Host = address.ToString();
        Port = port;
        this.allowLegacySyntheticMessages = allowLegacySyntheticMessages;
        this.credentials = credentials;
        responseRoot = $"wea/bus/replies/{credentials?.PrincipalId ?? ClientId}/";
        client = new MqttFactory().CreateManagedMqttClient();
        client.ApplicationMessageReceivedAsync += HandleApplicationMessageAsync;
        client.ConnectedAsync += _ => { SetState(MqttBusConnectionState.Connected); return Task.CompletedTask; };
        client.ConnectingFailedAsync += _ => { if (Volatile.Read(ref stopping) == 0) SetState(MqttBusConnectionState.Reconnecting); return Task.CompletedTask; };
        client.DisconnectedAsync += _ => { if (Volatile.Read(ref stopping) == 0) SetState(MqttBusConnectionState.Reconnecting); return Task.CompletedTask; };
    }

    public string ClientId { get; }
    public string Host { get; }
    public int Port { get; }
    public MqttBusStatus Status => Volatile.Read(ref status);
    public bool IsConnected => client.IsConnected;
    public bool IsDisposed => Volatile.Read(ref disposed) != 0;
    public event EventHandler<MqttBusStatus>? StatusChanged;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref started, 1, 0) != 0) throw new InvalidOperationException("MQTT bus connection can only be started once.");
        SetState(MqttBusConnectionState.Connecting);
        var clientOptionsBuilder = new MqttClientOptionsBuilder()
            .WithTcpServer(Host, Port)
            .WithClientId(ClientId)
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .WithKeepAlivePeriod(KeepAlive)
            .WithCleanStart(true);
        if (credentials is not null) clientOptionsBuilder.WithCredentials(credentials.UserName, credentials.Password);
        if (brokerSpkiPin is not null)
            clientOptionsBuilder.WithTlsOptions(tls => tls.UseTls()
                .WithSslProtocols(System.Security.Authentication.SslProtocols.Tls12)
                .WithCertificateValidationHandler(args => {
                    if (args.Certificate is null) return false;
                    using var cert = new System.Security.Cryptography.X509Certificates.X509Certificate2(args.Certificate);
                    var now = DateTime.UtcNow;
                    return now >= cert.NotBefore.ToUniversalTime() && now <= cert.NotAfter.ToUniversalTime() &&
                        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(brokerSpkiPin,
                            System.Security.Cryptography.SHA256.HashData(cert.PublicKey.ExportSubjectPublicKeyInfo()));
                }));
        var clientOptions = clientOptionsBuilder.Build();
        var managedOptions = new ManagedMqttClientOptionsBuilder()
            .WithClientOptions(clientOptions)
            .WithAutoReconnectDelay(ReconnectDelay)
            .Build();
        await client.StartAsync(managedOptions).WaitAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        await subscriptionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var filters = new List<MqttTopicFilter> { BuildFilter(responseRoot + "+") };
            lock (handlersGate)
            {
                filters.AddRange(handlers.Keys.Select(BuildFilter));
            }
            await client.SubscribeAsync(filters).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            subscriptionGate.Release();
        }
    }

    public async Task SubscribeAsync(string exactTopic, Func<MqttBusMessage, CancellationToken, Task> handler, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ValidateExactTopic(exactTopic);
        if (Volatile.Read(ref started) == 0 || Volatile.Read(ref stopping) != 0) throw new InvalidOperationException("Start the bus connection before registering handlers.");

        await subscriptionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            bool addBrokerSubscription;
            lock (handlersGate)
            {
                addBrokerSubscription = !handlers.ContainsKey(exactTopic);
                if (addBrokerSubscription) handlers.Add(exactTopic, new List<Func<MqttBusMessage, CancellationToken, Task>>());
                handlers[exactTopic].Add(handler);
            }
            if (addBrokerSubscription)
            {
                await client.SubscribeAsync(new[] { BuildFilter(exactTopic) }).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            subscriptionGate.Release();
        }
    }

    public async Task<bool> UnsubscribeAsync(string exactTopic, Func<MqttBusMessage, CancellationToken, Task> handler, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ValidateExactTopic(exactTopic);
        if (Volatile.Read(ref started) == 0 || Volatile.Read(ref stopping) != 0) throw new InvalidOperationException("MQTT bus connection is not running.");

        await subscriptionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            bool removeBrokerSubscription = false;
            lock (handlersGate)
            {
                if (!handlers.TryGetValue(exactTopic, out var registered) || !registered.Remove(handler)) return false;
                if (registered.Count == 0)
                {
                    handlers.Remove(exactTopic);
                    removeBrokerSubscription = true;
                }
            }

            if (removeBrokerSubscription)
                await client.UnsubscribeAsync(new[] { exactTopic }).WaitAsync(cancellationToken).ConfigureAwait(false);

            return true;
        }
        finally { subscriptionGate.Release(); }
    }

    /// <summary>Queues a bounded QoS 1 message. Completion only confirms ManagedClient queue acceptance, not MQTT acknowledgement or business execution.</summary>
    public Task PublishAsync(string topic, ReadOnlyMemory<byte> payload, string? correlationId = null, string? responseTopic = null, CancellationToken cancellationToken = default) =>
        PublishCoreAsync(topic, payload, correlationId, responseTopic, allowReservedResponseTopic: false, DateTimeOffset.UtcNow.Add(MaximumMessageLifetime), cancellationToken);

    public Task PublishWithExpiryAsync(string topic, ReadOnlyMemory<byte> payload, TimeSpan expiresAfter, string? correlationId = null, string? responseTopic = null, CancellationToken cancellationToken = default)
    {
        ValidateMessageLifetime(expiresAfter);
        return PublishCoreAsync(topic, payload, correlationId, responseTopic, allowReservedResponseTopic: false, DateTimeOffset.UtcNow.Add(expiresAfter), cancellationToken);
    }

    public async Task<bool> PublishClipboardNowAsync(string topic, ReadOnlyMemory<byte> payload, Func<bool> current, CancellationToken cancellationToken = default)
    {
                int maximum = topic.EndsWith("/to-device/png", StringComparison.Ordinal) ? MaximumClipboardPngBytes : MaximumPayloadBytes;
        if (!topic.StartsWith("wea/clipboard/", StringComparison.Ordinal) || payload.Length <= 0 || payload.Length > maximum) throw new ArgumentException("Invalid clipboard message.");
        ArgumentNullException.ThrowIfNull(current);
        if (!client.IsConnected || !current()) throw new InvalidOperationException("Clipboard session is not current.");
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        var message = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload.ToArray())
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).WithMessageExpiryInterval(15)
            .WithUserProperty(MessageIdProperty, Guid.NewGuid().ToString("N"))
            .WithUserProperty(ExpiresAtProperty, deadline.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)).Build();
        cancellationToken.ThrowIfCancellationRequested();
        if (!client.IsConnected || !current()) throw new InvalidOperationException("Clipboard session changed.");
        var result = await client.InternalClient.PublishAsync(message, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess) throw new InvalidOperationException("Clipboard publish was rejected.");
        return result.ReasonCode != MqttClientPublishReasonCode.NoMatchingSubscribers;
    }

    public Task ReplyAsync(MqttBusMessage request, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.CorrelationId) || request.ResponseTopic is null || !IsResponseTopicFor(request.ResponseTopic, request.CorrelationId)) throw new ArgumentException("A matching MQTT 5 response topic and correlation ID are required.", nameof(request));
        var expiresAtUtc = request.ExpiresAtUtc ?? throw new InvalidOperationException("The request does not carry a validated expiry deadline.");
        if (expiresAtUtc <= DateTimeOffset.UtcNow) throw new TimeoutException("The MQTT request has expired; no response was queued.");
        return PublishCoreAsync(request.ResponseTopic, payload, request.CorrelationId, responseTopic: null, allowReservedResponseTopic: true, expiresAtUtc, cancellationToken);
    }

    private async Task PublishCoreAsync(string topic, ReadOnlyMemory<byte> payload, string? correlationId, string? responseTopic, bool allowReservedResponseTopic, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken)
    {
        ValidateExactTopic(topic, allowReservedResponseTopic);
        if (payload.Length > MaximumPayloadBytes) throw new ArgumentOutOfRangeException(nameof(payload), "MQTT prototype payload limit is 1 MiB.");
        if (!string.IsNullOrEmpty(correlationId) && correlationId.Length > 128) throw new ArgumentOutOfRangeException(nameof(correlationId));
        if (responseTopic is not null)
        {
            if (responseTopic.StartsWith("wea/bus/replies/", StringComparison.Ordinal))
            {
                if (correlationId is null || !responseTopic.StartsWith(responseRoot, StringComparison.Ordinal) || !IsResponseTopicFor(responseTopic, correlationId))
                    throw new ArgumentException("Reserved response topics must match this client and correlation ID.", nameof(responseTopic));
            }
            else ValidateExactTopic(responseTopic);
        }
        if (Volatile.Read(ref started) == 0 || Volatile.Read(ref stopping) != 0) throw new InvalidOperationException("MQTT bus connection is not running.");
        if (!client.IsConnected) throw new InvalidOperationException("MQTT bus is disconnected; message was not queued.");
        cancellationToken.ThrowIfCancellationRequested();
        if (expiresAtUtc <= DateTimeOffset.UtcNow) throw new TimeoutException("The MQTT message expired before it could be queued.");
        TimeSpan remainingLifetime = expiresAtUtc - DateTimeOffset.UtcNow;
        if (remainingLifetime > MaximumMessageLifetime) throw new ArgumentOutOfRangeException(nameof(expiresAtUtc), "MQTT messages cannot outlive the two-minute prototype limit.");
        string messageId = Guid.NewGuid().ToString("N");
        uint brokerExpirySeconds = (uint)Math.Max(1, Math.Ceiling(remainingLifetime.TotalSeconds));

        var messageBuilder = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload.ToArray())
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithMessageExpiryInterval(brokerExpirySeconds)
            .WithUserProperty(MessageIdProperty, messageId)
            .WithUserProperty(ExpiresAtProperty, expiresAtUtc.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
        if (correlationId is not null) messageBuilder.WithCorrelationData(Encoding.UTF8.GetBytes(correlationId));
        if (responseTopic is not null) messageBuilder.WithResponseTopic(responseTopic);
        await client.EnqueueAsync(messageBuilder.Build()).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<MqttBusMessage> RequestAsync(string topic, ReadOnlyMemory<byte> payload, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (credentials is not null)
            throw new InvalidOperationException("Authenticated MQTT requests must name the expected response device identity.");
        return await RequestCoreAsync(topic, payload, timeout, expectedSourceDeviceId: null, Guid.NewGuid().ToString("N"), cancellationToken).ConfigureAwait(false);
    }

    public Task<MqttBusMessage> RequestAsync(string topic, ReadOnlyMemory<byte> payload, TimeSpan timeout, string expectedSourceDeviceId, CancellationToken cancellationToken = default)
    {
        if (!MqttBusSourceIdentity.IsValid(expectedSourceDeviceId)) throw new ArgumentException("A valid expected response device identity is required.", nameof(expectedSourceDeviceId));
        return RequestCoreAsync(topic, payload, timeout, expectedSourceDeviceId, Guid.NewGuid().ToString("N"), cancellationToken);
    }

    internal Task<MqttBusMessage> RequestAsyncWithCorrelationForTestsAsync(
        string topic, ReadOnlyMemory<byte> payload, TimeSpan timeout, string expectedSourceDeviceId,
        string correlationId, CancellationToken cancellationToken = default)
    {
        if (!MqttBusSourceIdentity.IsValid(expectedSourceDeviceId)) throw new ArgumentException("A valid expected response device identity is required.", nameof(expectedSourceDeviceId));
        if (string.IsNullOrWhiteSpace(correlationId) || correlationId.Length > 128) throw new ArgumentException("A bounded correlation ID is required.", nameof(correlationId));
        return RequestCoreAsync(topic, payload, timeout, expectedSourceDeviceId, correlationId, cancellationToken);
    }

    private async Task<MqttBusMessage> RequestCoreAsync(
        string topic, ReadOnlyMemory<byte> payload, TimeSpan timeout, string? expectedSourceDeviceId,
        string correlationId, CancellationToken cancellationToken)
    {
        if (timeout < TimeSpan.FromMilliseconds(50) || timeout > TimeSpan.FromMinutes(2)) throw new ArgumentOutOfRangeException(nameof(timeout));
        var responseTopic = responseRoot + correlationId;
        var expiresAtUtc = DateTimeOffset.UtcNow.Add(timeout);
        var pending = new PendingRequest(expectedSourceDeviceId);
        if (!pendingRequests.TryAdd(correlationId, pending)) throw new InvalidOperationException("Correlation ID collision.");
        try
        {
            await PublishCoreAsync(topic, payload, correlationId, responseTopic, allowReservedResponseTopic: false, expiresAtUtc, cancellationToken).ConfigureAwait(false);
            TimeSpan remaining = expiresAtUtc - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) throw new TimeoutException("MQTT request expired before a response arrived.");
            return await pending.Completion.Task.WaitAsync(remaining, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            pendingRequests.TryRemove(correlationId, out _);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref stopping, 1) != 0) return;
        shutdown.Cancel();
        foreach (var pending in pendingRequests.Values) pending.Completion.TrySetCanceled(cancellationToken);
        try
        {
            if (Volatile.Read(ref started) != 0) await client.StopAsync(cleanDisconnect: true).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            SetState(MqttBusConnectionState.Stopped);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (disposeGate)
        {
            if (IsDisposed) return ValueTask.CompletedTask;
            if (disposeTask is { IsCompleted: false }) return new ValueTask(disposeTask);
            disposeTask = DisposeCoreAsync();
            return new ValueTask(disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        var failures = new List<Exception>(4);
        try { await StopAsync().ConfigureAwait(false); }
        catch (Exception error) { failures.Add(new InvalidOperationException("WEA MQTT client stop failed.", error)); }
        try
        {
            client.Dispose();
            shutdown.Dispose();
            subscriptionGate.Dispose();
            Volatile.Write(ref disposed, 1);
        }
        catch (Exception error) { failures.Add(new InvalidOperationException("WEA MQTT client dispose failed.", error)); }
        if (failures.Count > 0) throw new AggregateException("WEA MQTT client cleanup reported an operation failure.", failures);
    }

    private async Task HandleApplicationMessageAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        var message = args.ApplicationMessage;
        var correlationId = message.CorrelationData is { Length: > 0 } correlationData ? Encoding.UTF8.GetString(correlationData) : null;
        var receivedAt = DateTimeOffset.UtcNow;
        if (!TryReadMessageMetadata(message, receivedAt, allowLegacySyntheticMessages, out var messageId, out var expiresAtUtc)) return;
        if (!TryReadSourceDeviceId(message, allowLegacySyntheticMessages, out var sourceDeviceId)) return;
        messageId ??= correlationId is null ? null : args.ClientId + ":" + message.Topic + ":" + correlationId;
        var dedupeScope = sourceDeviceId ?? ClientId;
        if (!deliveredMessages.TryAccept(dedupeScope, messageId, expiresAtUtc, receivedAt)) return;
        var envelope = new MqttBusMessage(message.Topic, message.PayloadSegment.AsSpan().ToArray(), correlationId, message.ResponseTopic, messageId, expiresAtUtc, sourceDeviceId);
        if (correlationId is not null && IsResponseTopicFor(message.Topic, correlationId) && message.Topic.StartsWith(responseRoot, StringComparison.Ordinal) && pendingRequests.TryGetValue(correlationId, out var pending))
        {
            if (pending.ExpectedSourceDeviceId is { } expectedSourceDeviceId && !StringComparer.Ordinal.Equals(expectedSourceDeviceId, envelope.SourceDeviceId))
                pending.Completion.TrySetException(new UnauthorizedAccessException("MQTT response came from an unexpected authenticated device."));
            else pending.Completion.TrySetResult(envelope);
            return;
        }

        Func<MqttBusMessage, CancellationToken, Task>[] routes;
        lock (handlersGate) routes = handlers.TryGetValue(message.Topic, out var registered) ? registered.ToArray() : Array.Empty<Func<MqttBusMessage, CancellationToken, Task>>();
        foreach (var route in routes)
        {
            if (envelope.IsExpired()) return;
            try { await route(envelope, shutdown.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { return; }
        }
    }

    private static void ValidateMessageLifetime(TimeSpan lifetime)
    {
        if (lifetime < TimeSpan.FromMilliseconds(50) || lifetime > MaximumMessageLifetime) throw new ArgumentOutOfRangeException(nameof(lifetime), "MQTT message lifetime must be between 50 milliseconds and two minutes.");
    }

    internal static bool TryReadMessageMetadata(MqttApplicationMessage message, DateTimeOffset receivedAt, out string? messageId, out DateTimeOffset expiresAtUtc) =>
        TryReadMessageMetadata(message, receivedAt, allowLegacySyntheticMessages: false, out messageId, out expiresAtUtc);

    internal static bool TryReadMessageMetadata(MqttApplicationMessage message, DateTimeOffset receivedAt, bool allowLegacySyntheticMessages, out string? messageId, out DateTimeOffset expiresAtUtc)
    {
        messageId = null;
        expiresAtUtc = default;
        var properties = message.UserProperties ?? new List<MqttUserProperty>();
        var idValues = properties.Where(property => property.Name == MessageIdProperty).Select(property => property.Value).ToArray();
        var expiryValues = properties.Where(property => property.Name == ExpiresAtProperty).Select(property => property.Value).ToArray();
        if (idValues.Length > 1 || expiryValues.Length > 1) return false;
        if (idValues.Length == 1)
        {
            if (string.IsNullOrWhiteSpace(idValues[0]) || idValues[0].Length > 128) return false;
            messageId = idValues[0];
        }
        else if (!allowLegacySyntheticMessages) return false;
        if (expiryValues.Length == 1)
        {
            if (!long.TryParse(expiryValues[0], NumberStyles.None, CultureInfo.InvariantCulture, out long expiryMilliseconds)) return false;
            try { expiresAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(expiryMilliseconds); }
            catch (ArgumentOutOfRangeException) { return false; }
            if (expiresAtUtc - receivedAt > MaximumMessageLifetime + ClockSkewTolerance) return false;
        }
        else
        {
            if (!allowLegacySyntheticMessages) return false;
            uint brokerLifetime = message.MessageExpiryInterval;
            if (brokerLifetime == 0) brokerLifetime = (uint)MaximumMessageLifetime.TotalSeconds;
            expiresAtUtc = receivedAt.AddSeconds(Math.Min(brokerLifetime, (uint)MaximumMessageLifetime.TotalSeconds));
        }
        return expiresAtUtc > receivedAt;
    }

    private static bool TryReadSourceDeviceId(MqttApplicationMessage message, bool allowMissingSyntheticIdentity, out string? sourceDeviceId)
    {
        sourceDeviceId = null;
        var values = (message.UserProperties ?? new List<MqttUserProperty>())
            .Where(property => property.Name == MqttBusSourceIdentity.PropertyName).Select(property => property.Value).ToArray();
        if (values.Length == 0) return allowMissingSyntheticIdentity;
        if (values.Length != 1 || !MqttBusSourceIdentity.IsValid(values[0])) return false;
        sourceDeviceId = values[0];
        return true;
    }

    private void SetState(MqttBusConnectionState next)
    {
        MqttBusStatus previous;
        MqttBusStatus updated;
        lock (handlersGate)
        {
            previous = status;
            if (previous.State == next) return;
            updated = new MqttBusStatus(next, next == MqttBusConnectionState.Connected ? previous.ConnectionEpoch + 1 : previous.ConnectionEpoch, DateTimeOffset.UtcNow);
            Volatile.Write(ref status, updated);
        }
        try { StatusChanged?.Invoke(this, updated); } catch (Exception) { }
    }

    private static MqttTopicFilter BuildFilter(string topic) => new MqttTopicFilterBuilder()
        .WithTopic(topic)
        .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
        .Build();

    private void ValidateExactTopic(string topic, bool allowReservedResponseTopic = false)
    {
        if (string.IsNullOrWhiteSpace(topic) || topic.Length > 512 || topic.Contains('+') || topic.Contains('#')) throw new ArgumentException("A bounded exact MQTT topic is required in the prototype API.", nameof(topic));
        if (!allowReservedResponseTopic && topic.StartsWith("wea/bus/replies/", StringComparison.Ordinal)) throw new ArgumentException("The response namespace is reserved for correlated requests.", nameof(topic));
        if (allowReservedResponseTopic && !topic.StartsWith("wea/bus/replies/", StringComparison.Ordinal)) throw new ArgumentException("Replies must use the reserved MQTT response namespace.", nameof(topic));
    }

    private static bool IsResponseTopicFor(string topic, string correlationId)
    {
        var segments = topic.Split('/');
        return segments.Length == 5 && segments[0] == "wea" && segments[1] == "bus" && segments[2] == "replies" &&
            segments[3].Length is > 0 and <= 128 && segments[4] == correlationId && correlationId.Length <= 128;
    }
}
