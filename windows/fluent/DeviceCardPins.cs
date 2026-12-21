using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wea.App;

internal sealed class DeviceCardPins
{
    const long MaxPinFileBytes = 1024 * 1024;
    static readonly Regex PackageId = new(@"\A[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*)+\z", RegexOptions.CultureInvariant);
    readonly string root;

    internal DeviceCardPins(string root = null) =>
        this.root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WEA", "device-card-pins-v1");

    internal static bool IsPackage(string package) => package is not null && package.Length <= 255 && PackageId.IsMatch(package);

    string FileFor(Guid identity) => identity != Guid.Empty ? Path.Combine(root, identity.ToString("N") + ".json") :
        throw new ArgumentException("A confirmed device identity is required.", nameof(identity));

    internal string[] Load(Guid identity) => LoadList(FileFor(identity), MaxPinFileBytes);
    string AdaptiveFile(Guid identity) => Path.ChangeExtension(FileFor(identity), ".adaptive.json");
    internal string[] LoadAdaptive(Guid identity) => LoadList(AdaptiveFile(identity), 512 * 260L + 16, 512);

    internal bool IsAdaptive(Guid identity, string package) => LoadAdaptive(identity).Contains(package, StringComparer.Ordinal);

    internal void SetAdaptive(Guid identity, string package, bool enabled)
    {
        if (!IsPackage(package)) throw new ArgumentException("Invalid application package.", nameof(package));
        var items = LoadAdaptive(identity);
        if (items.Contains(package, StringComparer.Ordinal) == enabled) return;
        if (enabled && items.Length >= 512) throw new InvalidOperationException("Too many adaptive application preferences.");
        SaveList(AdaptiveFile(identity), enabled ? items.Append(package).ToArray() :
            items.Where(item => !StringComparer.Ordinal.Equals(item, package)).ToArray());
    }

    // Legacy muted-apps files only stored opt-outs, not explicit opt-ins.
    // Never interpret an absent legacy entry as consent to forward audio.
    string AudioFile(Guid identity) => Path.ChangeExtension(FileFor(identity), ".audio-enabled-apps.json");
    string[] LoadAudio(Guid identity) => LoadList(AudioFile(identity), MaxPinFileBytes);

    internal bool IsAudioForwardingEnabled(Guid identity, string package) =>
        LoadAudio(identity).Contains(package, StringComparer.Ordinal);

    internal bool ShouldForwardAudio(Guid identity, string package)
    {
        try { return IsAudioForwardingEnabled(identity, package); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    internal void SetAudioForwarding(Guid identity, string package, bool enabled)
    {
        if (!IsPackage(package)) throw new ArgumentException("Invalid application package.", nameof(package));
        var items = LoadAudio(identity);
        if (items.Contains(package, StringComparer.Ordinal) == enabled) return;
        SaveList(AudioFile(identity), enabled ? items.Append(package).ToArray() :
            items.Where(item => item != package).ToArray(), MaxPinFileBytes);
    }

    const string MirrorAudioMarker = "wea.desktop.mirror";
    string MirrorAudioFile(Guid identity) => Path.ChangeExtension(FileFor(identity), ".mirror-audio.json");
    internal bool IsMirrorAudioEnabled(Guid identity) =>
        LoadList(MirrorAudioFile(identity), 512, 1).Contains(MirrorAudioMarker, StringComparer.Ordinal);
    internal void SetMirrorAudio(Guid identity, bool enabled)
    {
        if (IsMirrorAudioEnabled(identity) == enabled) return;
        SaveList(MirrorAudioFile(identity), enabled ? new[] { MirrorAudioMarker } : Array.Empty<string>(), 512);
    }

    static string[] LoadList(string file, long maxBytes, int? maxItems = null)
    {
        try
        {
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length > maxBytes) throw new InvalidDataException("App shortcuts are larger than allowed.");
            var packages = JsonSerializer.Deserialize<string[]>(input);
            if (packages is null || (maxItems.HasValue && packages.Length > maxItems.Value) || packages.Any(p => !IsPackage(p)) ||
                packages.Distinct(StringComparer.Ordinal).Count() != packages.Length)
                throw new InvalidDataException("App shortcut list is invalid.");
            return packages;
        }
        catch (FileNotFoundException) { return Array.Empty<string>(); }
        catch (DirectoryNotFoundException) { return Array.Empty<string>(); }
    }

    internal string[] Pin(Guid identity, string package)
    {
        if (!IsPackage(package)) throw new ArgumentException("Invalid package identifier.", nameof(package));
        var items = Load(identity);
        if (items.Contains(package, StringComparer.Ordinal)) return items;
        return Save(identity, items.Append(package).ToArray());
    }

    internal string[] Remove(Guid identity, string package)
    {
        var items = Load(identity);
        var remaining = items.Where(item => !StringComparer.Ordinal.Equals(item, package)).ToArray();
        return remaining.Length == items.Length ? items : Save(identity, remaining);
    }

    internal string[] Move(Guid identity, string package, int offset)
    {
        if (offset != -1 && offset != 1) throw new ArgumentOutOfRangeException(nameof(offset));
        var items = Load(identity);
        int at = Array.IndexOf(items, package);
        if (at < 0 || at + offset < 0 || at + offset >= items.Length) return items;
        (items[at], items[at + offset]) = (items[at + offset], items[at]);
        return Save(identity, items);
    }

    internal string[] MoveRelative(Guid identity, string package, string anchor, bool after)
    {
        var items = Load(identity);
        if (!IsPackage(package) || !IsPackage(anchor) || package == anchor ||
            !items.Contains(package, StringComparer.Ordinal) || !items.Contains(anchor, StringComparer.Ordinal)) return items;
        var order = items.Where(item => item != package).ToList();
        order.Insert(order.IndexOf(anchor) + (after ? 1 : 0), package);
        return order.SequenceEqual(items) ? items : Save(identity, order.ToArray());
    }

    string[] Save(Guid identity, string[] items) => SaveList(FileFor(identity),items,MaxPinFileBytes);
    static string[] SaveList(string file, string[] items, long maxBytes = long.MaxValue)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file));
        string next = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(next, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, items);
                if (output.Length > maxBytes) throw new InvalidDataException("App shortcut configuration is too large.");
                output.Flush(flushToDisk: true);
            }
            File.Move(next, file, overwrite: true);
            return items;
        }
        finally { if (File.Exists(next)) File.Delete(next); }
    }
}
