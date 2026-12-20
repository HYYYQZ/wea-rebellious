using System.Collections;
using System.Runtime.CompilerServices;

namespace Wea.MqttBus;

public sealed record ClipboardSubscriptionReceipt(string DeviceId, string ClientId, Guid ConnectionId, string Topic);

internal sealed class ClipboardSubscriptionEvidence
{
    private sealed class Entry
    {
        public required IDictionary Items;
        public required MqttBusPrincipal Principal;
        public required string Endpoint;
        public readonly Guid ConnectionId = Guid.NewGuid();
        public readonly Dictionary<string, long> Topics = new(StringComparer.Ordinal);
        public readonly Dictionary<string, long> Pending = new(StringComparer.Ordinal);
        public readonly HashSet<string> Ambiguous = new(StringComparer.Ordinal);
    }
    private readonly object gate = new();
    private readonly ConditionalWeakTable<IDictionary, object> usedSessions = new();
    private readonly Dictionary<string, Entry> active = new(StringComparer.Ordinal);

    internal void Connected(string clientId, string endpoint, IDictionary? items, MqttBusPrincipal? principal)
    {
        lock (gate)
        {
            active.Remove(clientId);
            if (items is null || String.IsNullOrWhiteSpace(endpoint) || principal?.Kind != MqttBusPrincipalKind.Device || usedSessions.TryGetValue(items, out _)) return;
            usedSessions.Add(items, new object());
            active[clientId] = new Entry { Items = items, Principal = principal, Endpoint = endpoint };
        }
    }
    internal void Disconnected(string clientId, IDictionary? items)
    {
        lock (gate) { if (active.TryGetValue(clientId, out var entry) && ReferenceEquals(entry.Items, items)) active.Remove(clientId); }
    }
    internal void Prepare(string clientId, IDictionary? items, string topic, long policyGeneration)
    {
        lock (gate)
        {
            if (!active.TryGetValue(clientId, out var entry) || !ReferenceEquals(entry.Items, items) || entry.Ambiguous.Contains(topic)) return;
            if (entry.Pending.ContainsKey(topic)) { entry.Pending.Remove(topic); entry.Topics.Remove(topic); entry.Ambiguous.Add(topic); }
            else entry.Pending[topic] = policyGeneration;
        }
    }
    internal void Subscription(string clientId, IDictionary? items, string topic, bool subscribed)
    {
        lock (gate)
        {
            if (!active.TryGetValue(clientId, out var entry) || !ReferenceEquals(entry.Items, items)) return;
            if (!subscribed) { entry.Topics.Remove(topic); entry.Pending.Remove(topic); }
            else if (!entry.Ambiguous.Contains(topic) && entry.Pending.Remove(topic, out var generation)) entry.Topics[topic] = generation;
        }
    }
    internal ClipboardSubscriptionReceipt? Find(string clientId, string endpoint, IDictionary? items, string deviceId, string topic, MqttBusAuthorizationPolicy policy)
    {
        lock (gate)
        {
            if (!active.TryGetValue(clientId, out var entry) || !ReferenceEquals(entry.Items, items) || !StringComparer.Ordinal.Equals(entry.Endpoint, endpoint) ||
                !StringComparer.Ordinal.Equals(entry.Principal.Identity, deviceId) || !entry.Topics.TryGetValue(topic, out var generation) ||
                !policy.ClipboardSubscriptionIsCurrent(entry.Principal, topic, generation)) return null;
            return new ClipboardSubscriptionReceipt(deviceId, clientId, entry.ConnectionId, topic);
        }
    }
    internal bool IsCurrent(string clientId, IDictionary? items, ClipboardSubscriptionReceipt receipt, long expectedGeneration, MqttBusAuthorizationPolicy policy)
    {
        lock (gate)
        {
            return StringComparer.Ordinal.Equals(clientId, receipt.ClientId) &&
                active.TryGetValue(clientId, out var entry) && ReferenceEquals(items, entry.Items) &&
                entry.ConnectionId == receipt.ConnectionId && StringComparer.Ordinal.Equals(entry.Principal.Identity, receipt.DeviceId) &&
                entry.Topics.TryGetValue(receipt.Topic, out var generation) && generation == expectedGeneration &&
                policy.ClipboardSubscriptionIsCurrent(entry.Principal, receipt.Topic, generation);
        }
    }
    internal void Clear() { lock (gate) active.Clear(); }
}
