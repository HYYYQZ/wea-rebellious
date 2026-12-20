using System;
using System.IO;

namespace Wea.App;

// A preference never authorizes a device: only the presently selected
// logical device is eligible, and launch must independently verify its session.
internal sealed class NotificationLaunchConsent
{
    private readonly object gate = new();
    private readonly string directory;
    private Guid selected;
    private bool enabled;

    internal NotificationLaunchConsent() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WEA", "notification-launch-v1")) { }

    internal NotificationLaunchConsent(string directory) =>
        this.directory = directory ?? throw new ArgumentNullException(nameof(directory));

    internal bool SelectAuthenticated(Guid device, string transport, Guid boundDevice, string boundTransport)
    {
        if (device == Guid.Empty || device != boundDevice || String.IsNullOrWhiteSpace(transport) ||
            !StringComparer.Ordinal.Equals(transport,boundTransport)) return false;
        Select(device);
        return true;
    }

    internal void Select(Guid id)
    {
        lock (gate)
        {
            if (id == selected) return;
            selected = id;
            enabled = id != Guid.Empty && DefaultFor(id);
        }
    }

    private string DisabledMarker(Guid id) => Path.Combine(directory, id.ToString("N") + ".disabled");

    private bool DefaultFor(Guid id)
    {
        try { _ = File.GetAttributes(DisabledMarker(id)); return false; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal bool SetEnabled(Guid id, bool value)
    {
        lock (gate)
        {
            if (id == Guid.Empty || id != selected) return false;
            string path = DisabledMarker(id);
            if (value)
            {
                if (!DefaultFor(id)) File.Delete(path);
            }
            else
            {
                // Fail closed in this session even if persistence is unavailable.
                enabled = false;
                Directory.CreateDirectory(directory);
                using var marker = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write);
            }
            enabled = value;
            return true;
        }
    }

    internal bool IsSelected(Guid id) { lock (gate) return id != Guid.Empty && id == selected; }
    internal bool Allows(Guid id) { lock (gate) return enabled && id != Guid.Empty && id == selected; }
}