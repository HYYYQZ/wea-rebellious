using System.Text.Json;

namespace Wea.Notification;

public sealed record NotificationChannelKey(Guid DeviceId, string Package, string ChannelId);
public sealed record RecentNotificationChannel(Guid EventId, NotificationChannelKey? Key,
    string AppName, string Package, DateTimeOffset ReceivedAt);

// Stores only routing identifiers. Recent entries are bounded, RAM-only, and never contain notification content.
public sealed class NotificationChannelFilter
{
    private const int MaximumRules = 2048;
    private const int RecentLimit = 20;
    private const int RememberedDevices = 32;
    private readonly object sync = new();
    private readonly string path;
    private HashSet<NotificationChannelKey> rules;
    private readonly Dictionary<Guid, List<RecentNotificationChannel>> recent = new();
    private readonly LinkedList<Guid> deviceOrder = new();
    public bool CouldNotLoadRules { get; }

    public NotificationChannelFilter(string path)
    {
        this.path = Path.GetFullPath(path);
        rules = new();
        try
        {
            if (!File.Exists(this.path)) return;
            using var stream = File.OpenRead(this.path);
            if (stream.Length > 10 * 1024 * 1024) throw new InvalidDataException();
            var loaded = JsonSerializer.Deserialize<NotificationChannelKey[]>(stream);
            if (loaded is null || loaded.Length > MaximumRules || loaded.Any(k => !Valid(k)))
                throw new InvalidDataException();
            rules = loaded.ToHashSet();
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            CouldNotLoadRules = true;
        }
    }

    private static bool Valid(NotificationChannelKey? key) =>
        key is not null && key.DeviceId != Guid.Empty &&
        key.Package is { Length: > 0 and <= 255 } package &&
        package.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_') &&
        NotificationParser.IsUsableChannel(key.ChannelId);

    private static NotificationChannelKey? Key(Guid deviceId, NotificationEvent value) =>
        NotificationParser.IsUsableChannel(value.ChannelId) ? new(deviceId, value.Package, value.ChannelId!) : null;

    public bool IsBlocked(Guid deviceId, NotificationEvent value)
    {
        var key = Key(deviceId, value);
        lock (sync) return key is not null && rules.Contains(key);
    }

    public void Remember(Guid deviceId, NotificationEvent value, DateTimeOffset receivedAt)
    {
        if (deviceId == Guid.Empty) return;
        lock (sync)
        {
            if (!recent.TryGetValue(deviceId, out var list))
            {
                if (recent.Count >= RememberedDevices)
                {
                    recent.Remove(deviceOrder.First!.Value);
                    deviceOrder.RemoveFirst();
                }
                recent.Add(deviceId, list = new());
            }
            deviceOrder.Remove(deviceId);
            deviceOrder.AddLast(deviceId);
            if (list.Any(x => x.EventId == value.EventId)) return;
            list.Insert(0, new(value.EventId, Key(deviceId, value), value.AppName, value.Package, receivedAt));
            if (list.Count > RecentLimit) list.RemoveAt(RecentLimit);
        }
    }

    public RecentNotificationChannel[] Recent(Guid deviceId)
    {
        lock (sync) return recent.TryGetValue(deviceId, out var list) ? list.ToArray() : [];
    }

    public NotificationChannelKey[] Rules(Guid deviceId)
    {
        lock (sync) return rules.Where(x => x.DeviceId == deviceId)
            .OrderBy(x => x.Package, StringComparer.Ordinal).ThenBy(x => x.ChannelId, StringComparer.Ordinal).ToArray();
    }

    public void SetBlocked(NotificationChannelKey key, bool blocked)
    {
        if (!Valid(key)) throw new ArgumentException("A device, package, and exact channel are required.", nameof(key));
        lock (sync)
        {
            if (CouldNotLoadRules) throw new IOException("Could not read the notification filter rules.");
            if (rules.Contains(key) == blocked) return;
            var next = new HashSet<NotificationChannelKey>(rules);
            if (blocked) next.Add(key); else next.Remove(key);
            if (next.Count > MaximumRules) throw new InvalidOperationException("Notification filter limit reached.");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, next);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temp, path, overwrite: true);
                rules = next;
            }
            finally { try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }
    }
}
