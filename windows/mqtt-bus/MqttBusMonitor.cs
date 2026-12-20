using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using MQTTnet;

namespace Wea.MqttBus;

internal sealed record MqttMonitorRow(DateTimeOffset Time, string Stage, string Source, string Topic, string Type, int Qos, int Length, string Properties, string Projection);

// Only bounded, allowlisted projections are queued. Original payloads, user
// properties other than validated IDs/expiry, and CONNECT data are never queued.
internal sealed class MqttBusMonitor : IDisposable
{
    private const int MaximumPayload = 4096, MaximumRows = 256, MaximumRowBytes = 2048, MaximumRowsBytes = 256 * 1024;
    private readonly Channel<(int Epoch, MqttMonitorRow Row)> queue = Channel.CreateBounded<(int, MqttMonitorRow)>(
        new BoundedChannelOptions(128) { SingleReader = false, FullMode = BoundedChannelFullMode.Wait });
    private readonly object gate = new();
    private readonly Queue<MqttMonitorRow> rows = new();
    private readonly CancellationTokenSource stopping = new();
    private int epoch;
    private int rowBytes;
    private int dropped;
    private int active = 1;
    private int captureCalls;
    internal int CaptureCalls => Volatile.Read(ref captureCalls);

    internal MqttBusMonitor() => _ = Task.Run(ProcessAsync);
    internal void Capture(string source, MqttApplicationMessage message)
    {
        Interlocked.Increment(ref captureCalls);
        int generation = Volatile.Read(ref epoch);
        if (Volatile.Read(ref active) == 0 || !TryTopic(message.Topic, out string topic)) return;
        var payload = message.PayloadSegment.AsMemory();
        var (type, projection) = Project(payload);
        string properties = ProjectProperties(message);
        var row = new MqttMonitorRow(DateTimeOffset.Now, "授权后发布", source, topic, type,
            (int)message.QualityOfServiceLevel, payload.Length, properties, projection);
        if (Volatile.Read(ref active) != 0 && generation == Volatile.Read(ref epoch))
        {
            if (RowBytes(row) > MaximumRowBytes || !queue.Writer.TryWrite((generation, row))) Interlocked.Increment(ref dropped);
        }
    }
    private static bool TryTopic(string? value, out string topic)
    {
        topic = "";
        if (value is null || value.Length > 200) return false;
        var parts = value.Split('/');
        if (parts.Length == 4 && parts[0] == "wea" && parts[1] == "devices" && TryGuid(parts[2], out var device) &&
            (parts[3] == "notifications" || parts[3] == "commands"))
        { topic = $"wea/devices/{device:D}/{parts[3]}"; return true; }
        if (parts.Length == 5 && parts[0] == "wea" && parts[1] == "bus" && parts[2] == "replies" &&
            TryGuid(parts[4], out var correlation))
        { topic = "wea/bus/replies/[已隐藏]/" + correlation.ToString("N"); return true; }
        return false;
    }
    private static string ProjectProperties(MqttApplicationMessage message)
    {
        string id = "", expiry = "", correlation = "";
        int idCount = 0, expiryCount = 0, count = 0;
        foreach (var p in message.UserProperties ?? Enumerable.Empty<MQTTnet.Packets.MqttUserProperty>())
        {
            if (++count > 32) return "[属性超限]";
            if (p.Name == "wea-message-id") { idCount++; if (TryGuid(p.Value, out var guid)) id = guid.ToString("N"); }
            if (p.Name == "wea-expires-at-utc-ms") { expiryCount++; if (p.Value?.Length is > 0 and <= 19 && long.TryParse(p.Value, NumberStyles.None, CultureInfo.InvariantCulture, out long n) && n > 0) expiry = n.ToString(CultureInfo.InvariantCulture); }
        }
        if (message.CorrelationData is { Length: 32 or 36 } bytes && bytes.All(b => b <= 127))
        {
            string candidate = Encoding.ASCII.GetString(bytes);
            if (TryGuid(candidate, out var guid)) correlation = guid.ToString("N");
        }
        return $"messageId={(idCount == 1 && id.Length != 0 ? id : "未验证")}; correlation={(correlation.Length != 0 ? correlation : "未验证")}; expiryMs={(expiryCount == 1 && expiry.Length != 0 ? expiry : "未验证")}; mqttExpirySeconds={message.MessageExpiryInterval}";
    }
    private static (string Type, string Projection) Project(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length is 0 or > MaximumPayload) return ("未知", "[内容隐藏；长度超限或为空]");
        try
        {
            using var doc = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 8 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String)
                return ("未知", "[未知内容隐藏]");
            foreach (string name in new[] { "type", "version", "eventId", "result", "apps", "packages" })
                if (root.EnumerateObject().Count(property => property.NameEquals(name)) > 1) return ("未知", "[重复字段，内容隐藏]");
            string type = t.ValueEquals("notification") ? "notification" :
                t.ValueEquals("notification-ack") ? "notification-ack" :
                t.ValueEquals("app-catalog-request") ? "app-catalog-request" :
                t.ValueEquals("app-catalog-response") ? "app-catalog-response" : "";
            if (type.Length == 0) return ("未知", "[未知内容隐藏]");
            string eventId = root.TryGetProperty("eventId", out var id) && id.ValueKind == JsonValueKind.String && TryGuid(id.GetString(), out var guid) ? guid.ToString("N") : "未验证";
            string result = root.TryGetProperty("result", out var resultValue) && resultValue.ValueKind == JsonValueKind.String && resultValue.ValueEquals("toast-submitted") ? "toast-submitted" : "未验证";
            int count = root.TryGetProperty("apps", out var apps) && apps.ValueKind == JsonValueKind.Array ? apps.GetArrayLength() :
                root.TryGetProperty("packages", out var packages) && packages.ValueKind == JsonValueKind.Array ? packages.GetArrayLength() : -1;
            bool versionOk = root.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out int v) && v == 1;
            if ((type == "notification" && (!versionOk || eventId == "未验证")) ||
                (type == "notification-ack" && (eventId == "未验证" || result == "未验证")) ||
                ((type == "app-catalog-request" || type == "app-catalog-response") && !versionOk) ||
                (type == "app-catalog-response" && (count < 0 || count > 2000))) return ("未知", "[协议字段未通过，内容隐藏]");
            return (type, $"白名单投影：type={type}; eventId={eventId}; result={result}; count={(count >= 0 && count <= 2000 ? count.ToString(CultureInfo.InvariantCulture) : "未提供")}");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException) { return ("未知", "[无效内容隐藏]"); }
    }
    private async Task ProcessAsync()
    {
        try
        {
            await foreach (var item in queue.Reader.ReadAllAsync(stopping.Token))
                lock (gate)
                {
                    if (Volatile.Read(ref active) == 0 || item.Epoch != Volatile.Read(ref epoch)) continue;
                    int bytes = RowBytes(item.Row);
                    while (rows.Count >= MaximumRows || rowBytes + bytes > MaximumRowsBytes) rowBytes -= RowBytes(rows.Dequeue());
                    rows.Enqueue(item.Row);
                    rowBytes += bytes;
                }
        }
        catch (OperationCanceledException) { }
    }
    private static bool TryGuid(string? value, out Guid result)
    {
        result = Guid.Empty;
        return value is not null && ((value.Length == 32 && Guid.TryParseExact(value, "N", out result)) ||
            (value.Length == 36 && Guid.TryParseExact(value, "D", out result)));
    }
    internal MqttMonitorRow[] Snapshot() { lock (gate) return rows.ToArray(); }
    internal int Dropped => Volatile.Read(ref dropped);
    private static int RowBytes(MqttMonitorRow row) => Encoding.UTF8.GetByteCount(row.Stage) + Encoding.UTF8.GetByteCount(row.Source) + Encoding.UTF8.GetByteCount(row.Topic) + Encoding.UTF8.GetByteCount(row.Type) + Encoding.UTF8.GetByteCount(row.Properties) + Encoding.UTF8.GetByteCount(row.Projection) + 64;
    internal void Clear() { lock (gate) { Interlocked.Increment(ref epoch); rows.Clear(); rowBytes = 0; Interlocked.Exchange(ref dropped, 0); } }
    public void Dispose()
    {
        lock (gate) { if (Interlocked.Exchange(ref active, 0) == 0) return; Interlocked.Increment(ref epoch); rows.Clear(); rowBytes = 0; }
        queue.Writer.TryComplete(); stopping.Cancel();
        while (queue.Reader.TryRead(out _)) { }
    }
}
