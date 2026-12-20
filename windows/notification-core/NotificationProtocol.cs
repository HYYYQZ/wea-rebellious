using System.Text;
using System.Text.Json;

namespace Wea.Notification;

// The v1 format is compatible with the previous companion's notification line.
// Parsing does not authenticate the sender or authorize notification access.
public sealed record NotificationEvent(Guid EventId, string Package, string AppName, string Title, string Text, bool Sensitive) { public string? ChannelId { get; init; } public override string ToString() => "NotificationEvent([redacted])"; }

public static class NotificationParser
{
    public const int MaximumLineBytes = 16 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static bool TryParse(ReadOnlySpan<byte> bytes, out NotificationEvent? notification)
    {
        notification = null;
        if (bytes.Length == 0 || bytes.Length > MaximumLineBytes) return false;
        try
        {
            string json = Utf8.GetString(bytes);
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in root.EnumerateObject()) if (!names.Add(p.Name)) return false;
            if (!root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int v) || v != 1 ||
                !RequiredString(root, "type", 32, out var type) || type != "notification" ||
                !RequiredString(root, "package", 255, out var package) || !ValidPackage(package) ||
                !RequiredString(root, "title", 512, out var title) ||
                !RequiredString(root, "text", 4096, out var text) ||
                !RequiredString(root, "eventId", 36, out var idText) || !Guid.TryParseExact(idText, "D", out var id) || id == Guid.Empty ||
                !root.TryGetProperty("sensitive", out var sensitive) || (sensitive.ValueKind != JsonValueKind.True && sensitive.ValueKind != JsonValueKind.False)) return false;
            string appName = "未知应用";
            if (root.TryGetProperty("appName", out var app))
            {
                if (app.ValueKind != JsonValueKind.String) return false;
                var supplied = app.GetString();
                if (string.IsNullOrWhiteSpace(supplied) || supplied.Length > 255) return false;
                appName = supplied;
            }
            string? channelId = null;
            if (root.TryGetProperty("channelId", out var channel) && channel.ValueKind == JsonValueKind.String)
            {
                var suppliedChannel = channel.GetString();
                if (IsUsableChannel(suppliedChannel)) channelId = suppliedChannel;
            }
            notification = new NotificationEvent(id, package, appName, title, text, sensitive.GetBoolean()) { ChannelId = channelId };
            return true;
        }
        catch (Exception e) when (e is JsonException or DecoderFallbackException or ArgumentException or InvalidOperationException) { return false; }
    }

    internal static bool IsUsableChannel(string? channel) =>
        channel is { Length: > 0 and <= 512 } && !string.IsNullOrWhiteSpace(channel) && !channel.Any(char.IsControl);

    private static bool RequiredString(JsonElement obj, string key, int max, out string value)
    {
        value = string.Empty;
        if (!obj.TryGetProperty(key, out var element) || element.ValueKind != JsonValueKind.String) return false;
        var text = element.GetString();
        if (text is null || text.Length > max) return false;
        value = text;
        return true;
    }

    private static bool ValidPackage(string package)
    {
        if (package.Length == 0 || package[0] == '.' || package[^1] == '.') return false;
        bool dot = false;
        foreach (var c in package)
        {
            if (c == '.') { if (dot) return false; dot = true; }
            else if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_') dot = false;
            else return false;
        }
        return true;
    }
}

// One instance per connection. Bounds memory before JSON parsing and retains
// bytes belonging to the next line. Partial EOF and oversized lines fail closed.
public sealed class BoundedNotificationLineReader
{
    private readonly Stream input;
    private readonly byte[] buffer = new byte[4096];
    private int offset, available;
    public BoundedNotificationLineReader(Stream input)
    {
        this.input = input ?? throw new ArgumentNullException(nameof(input));
        if (!input.CanRead) throw new ArgumentException("Readable stream required", nameof(input));
    }
    public async Task<byte[]?> ReadAsync(CancellationToken cancellationToken = default)
    {
        using var line = new MemoryStream();
        while (true)
        {
            if (offset == available)
            {
                available = await input.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                offset = 0;
                if (available == 0)
                {
                    if (line.Length != 0) throw new EndOfStreamException("Incomplete notification line");
                    return null;
                }
            }
            int end = Array.IndexOf(buffer, (byte)'\n', offset, available - offset);
            int count = (end < 0 ? available : end) - offset;
            if (line.Length + count > NotificationParser.MaximumLineBytes + 1) throw new InvalidDataException("Notification line too long");
            line.Write(buffer, offset, count);
            offset += count;
            if (end < 0) continue;
            offset++;
            var bytes = line.ToArray();
            int length = bytes.Length;
            if (length > 0 && bytes[length - 1] == (byte)'\r') length--;
            if (length > NotificationParser.MaximumLineBytes) throw new InvalidDataException("Notification line too long");
            if (length != bytes.Length) Array.Resize(ref bytes, length);
            return bytes;
        }
    }
}
public interface INotificationSink
{
    // True only after the interactive-session sink confirms acceptance, not merely queueing.
    Task<bool> DeliverAsync(NotificationEvent value, CancellationToken cancellationToken);
}

// Optional extension for transports that carry a validated event deadline.
public interface IExpiringNotificationSink
{
    Task<bool> DeliverAsync(NotificationEvent value, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken);
}

public enum NotificationResult { Accepted, Rejected, Retry }
public readonly record struct NotificationProcessingResult(NotificationResult Result, bool Duplicate);

// The caller must supply an authenticated, stable device identity. This class
// deliberately does not create sockets, authorize peers, persist or log payloads.
public sealed class NotificationProcessor
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Queue<(Guid Device, Guid Event)> order = new();
    private readonly HashSet<(Guid Device, Guid Event)> delivered = new();
    private readonly INotificationSink sink;
    private readonly int capacity;
    private readonly TimeSpan timeout;
    // At most one uncertain delivery may exist. Do not call the sink again
    // until it completes; a late acceptance is recorded before any retry.
    private Task<bool>? pending;
    private (Guid Device, Guid Event) pendingKey;
    private CancellationTokenSource? pendingCancellation;
    private Task? pendingCancellationTask;

    public NotificationProcessor(INotificationSink sink, int capacity = 512, TimeSpan? deliveryTimeout = null)
    {
        this.sink = sink ?? throw new ArgumentNullException(nameof(sink));
        if (capacity < 1 || capacity > 4096) throw new ArgumentOutOfRangeException(nameof(capacity));
        timeout = deliveryTimeout ?? TimeSpan.FromSeconds(10);
        if (timeout < TimeSpan.FromMilliseconds(10) || timeout > TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(deliveryTimeout));
        this.capacity = capacity;
    }
    private void ReconcileCompleted()
    {
        if (pending is null || !pending.IsCompleted || (pendingCancellationTask is not null && !pendingCancellationTask.IsCompleted)) return;
        try
        {
            if (pending.GetAwaiter().GetResult() && delivered.Add(pendingKey))
            {
                order.Enqueue(pendingKey);
                while (order.Count > capacity) delivered.Remove(order.Dequeue());
            }
        }
        catch (Exception) { /* uncertain/failed delivery is never acknowledged */ }
        pendingCancellation?.Dispose(); pendingCancellation = null; pendingCancellationTask = null; pending = null;
    }
    private void TryCancelPending()
    {
        var source = pendingCancellation;
        if (source is null || pendingCancellationTask is not null) return;
        // Cancellation callbacks are foreign code and may block indefinitely.
        pendingCancellationTask = Task.Run(() => { try { source.Cancel(); } catch (Exception) { } });
    }
    public Task<NotificationResult> ProcessAsync(Guid authenticatedDevice, byte[] line, CancellationToken cancellationToken = default) =>
        ProcessAsync(authenticatedDevice, line, null, cancellationToken);

    public async Task<NotificationResult> ProcessAsync(Guid authenticatedDevice, byte[] line, DateTimeOffset? expiresAtUtc, CancellationToken cancellationToken = default) =>
        (await ProcessDetailedAsync(authenticatedDevice, line, expiresAtUtc, cancellationToken).ConfigureAwait(false)).Result;

    public async Task<NotificationProcessingResult> ProcessDetailedAsync(Guid authenticatedDevice, byte[] line, DateTimeOffset? expiresAtUtc, CancellationToken cancellationToken = default)
    {
        if (authenticatedDevice == Guid.Empty || line == null || !NotificationParser.TryParse(line, out var parsed)) return new(NotificationResult.Rejected, false);
        if (expiresAtUtc is { } deadline && deadline <= DateTimeOffset.UtcNow) return new(NotificationResult.Rejected, false);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ReconcileCompleted();
            var key = (authenticatedDevice, parsed!.EventId);
            if (delivered.Contains(key)) return new(NotificationResult.Accepted, true);
            if (pending is not null) return new(NotificationResult.Retry, false);
            cancellationToken.ThrowIfCancellationRequested();
            pendingCancellation = new CancellationTokenSource();
            pendingKey = key;
            try
            {
                var deliveryToken = pendingCancellation.Token;
                // A sink can block before returning its Task. Isolate the entire
                // invocation so the deadline also covers that synchronous work.
                pending = Task.Run(() =>
                {
                    deliveryToken.ThrowIfCancellationRequested();
                    Task<bool> delivery = expiresAtUtc is { } expiry && sink is IExpiringNotificationSink expiring
                        ? expiring.DeliverAsync(parsed, expiry, deliveryToken)
                        : sink.DeliverAsync(parsed, deliveryToken);
                    return delivery ?? throw new InvalidOperationException("Notification sink returned no task");
                });
                bool accepted = await pending.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
                ReconcileCompleted();
                return new(accepted ? NotificationResult.Accepted : NotificationResult.Retry, false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                TryCancelPending(); pending ??= Task.FromResult(false); ReconcileCompleted(); throw;
            }
            catch (Exception)
            {
                TryCancelPending();
                // A synchronous sink exception can still have registered callbacks.
                // Keep its token quarantined until cancellation has actually returned.
                pending ??= Task.FromResult(false);
                ReconcileCompleted();
                return new(NotificationResult.Retry, false);
            }
        }
        finally { gate.Release(); }
    }
}
