using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Wea.App;

internal sealed class PairedDeviceNotes
{
    internal const int MaxLength = 72;
    readonly string root;

    internal PairedDeviceNotes(string root = null) =>
        this.root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WEA", "paired-device-notes-v1");

    string FileFor(Guid id) => id != Guid.Empty ? Path.Combine(root, id.ToString("N") + ".json") :
        throw new ArgumentException("A logical device identity is required.", nameof(id));

    internal static string Normalize(string note)
    {
        var normalized = note?.Trim() ?? "";
        if (normalized.Length > MaxLength || normalized.Any(char.IsControl) ||
            normalized.Any(c => c is '\u061C' or '\u200E' or '\u200F' or >= '\u202A' and <= '\u202E'
                or >= '\u2066' and <= '\u2069'))
            throw new ArgumentException("Invalid local device note.", nameof(note));
        // Reject unpaired UTF-16 (which would otherwise silently become a
        // replacement character on save). Emoji/supplementary glyphs are fine.
        _ = new UTF8Encoding(false, true).GetByteCount(normalized);
        return normalized;
    }

    internal string Load(Guid id)
    {
        try
        {
            using var input = new FileStream(FileFor(id), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length > MaxLength * 6L + 2) throw new InvalidDataException("Device note is too large.");
            return Normalize(JsonSerializer.Deserialize<string>(input));
        }
        catch (FileNotFoundException) { return ""; }
        catch (DirectoryNotFoundException) { return ""; }
    }

    internal void Save(Guid id, string value)
    {
        string path = FileFor(id);
        var note = Normalize(value);
        if (note.Length == 0) { if (Directory.Exists(root)) File.Delete(path); return; }
        Directory.CreateDirectory(root);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, note);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
