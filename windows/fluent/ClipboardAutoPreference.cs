using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Wea.App;

// Contains only a per-pairing opt-in, never sender/recipient credentials or content.
internal sealed class ClipboardAutoPreference
{
    private readonly string root;
    private readonly HashSet<Guid> suspended = new();
    private const string OptIn = "WEA clipboard auto-send opt-in v1";

    internal ClipboardAutoPreference(string root = null) =>
        this.root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WEA", "clipboard-auto-v1");

    private string Marker(Guid id) => Path.Combine(root, id.ToString("N") + ".enabled");

    internal bool IsEnabled(Guid id)
    {
        if (id == Guid.Empty || suspended.Contains(id)) return false;
        try
        {
            var file = new FileInfo(Marker(id));
            return file.Length == OptIn.Length && File.ReadAllText(file.FullName, Encoding.UTF8) == OptIn;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal void SetEnabled(Guid id, bool enabled)
    {
        if (id == Guid.Empty) throw new ArgumentException("A paired device is required.", nameof(id));
        if (!enabled)
        {
            suspended.Add(id);
            try { File.Delete(Marker(id)); } catch (DirectoryNotFoundException) { }
            suspended.Remove(id);
            return;
        }
        Directory.CreateDirectory(root);
        string temp = Marker(id) + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, OptIn, new UTF8Encoding(false));
            File.Move(temp, Marker(id), overwrite: true);
            suspended.Remove(id);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}