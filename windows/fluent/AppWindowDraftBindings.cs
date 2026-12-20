#if WEA_LOCAL_DRAFT_PREVIEW
using System;
using System.IO;
using System.Linq;
using System.Windows.Input;

namespace Wea.Fluent;

internal sealed class AppWindowDraftBindings
{
    // Slots represent Enter, Shift+Enter and Ctrl+Enter. The map is always a permutation.
    readonly string file;
    static readonly string[] names = { "Enter", "Shift+Enter", "Ctrl+Enter" };
    readonly int[] actionBySlot = { 0, 1, 2 };
    internal static AppWindowDraftBindings Current { get; } =
        new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WEA","draft-shortcuts-v1.txt"));

    internal AppWindowDraftBindings(string file)
    {
        this.file = file;
        try
        {
            using var s = new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read | FileShare.Delete);
            if (s.Length != 3) return;
            var bytes = new byte[3];
            s.ReadExactly(bytes);
            if (bytes.Any(v => v > 2) || bytes.Distinct().Count() != 3) return;
            for (int i = 0; i < 3; i++) actionBySlot[i] = bytes[i];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {}
    }
    internal int SlotFor(int action) => Array.IndexOf(actionBySlot, action);
    internal int ActionAt(int slot) => slot is >= 0 and < 3 ? actionBySlot[slot] : -1;
    internal static string NameAt(int slot) => names[slot];
    internal static int Slot(ModifierKeys key) => key switch
    {
        ModifierKeys.None => 0, ModifierKeys.Shift => 1, ModifierKeys.Control => 2, _ => -1
    };

    internal bool Change(int action, int slot)
    {
        int previous = SlotFor(action);
        if(previous < 0 || slot is < 0 or >= 3) return false;
        if (previous == slot) return true;
        byte[] next = actionBySlot.Select(i => (byte)i).ToArray();
        (next[previous],next[slot]) = (next[slot],next[previous]);
        string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(temporary,next);
            File.Move(temporary,file,overwrite:true);
            for (int i=0; i<3; i++) actionBySlot[i]=next[i];
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {}
        }
    }
}
#endif
