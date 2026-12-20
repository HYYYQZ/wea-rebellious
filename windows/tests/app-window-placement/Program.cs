using System;
using System.Drawing;
using System.IO;
using Wea.Fluent;

string root = Path.Combine(Path.GetTempPath(), "wea-placement-tests-" + Guid.NewGuid().ToString("N"));
int passes = 0;
void Check(bool ok, string label)
{
    if (!ok) throw new Exception(label);
    Console.WriteLine("PASS " + label);
    passes++;
}
try
{
    var id = Guid.NewGuid();
    const string package = "org.test.Demo";
    AppWindowPlacement At(string name = package, bool adaptive = true, Guid? key = null) =>
        AppWindowPlacement.Create(key ?? id, name, adaptive, root);
    Check(At(key: Guid.Empty) == null && At("../invalid") == null, "requires confirmed identity and valid package");
    var adaptive = At();
    var fixedMode = At(adaptive: false);
    var saved = new Rectangle(-700, 100, 620, 710);
    adaptive.Save(saved);
    var legacyFile = Directory.GetFiles(root)[0];
    File.WriteAllText(legacyFile, "{\"X\":-700,\"Y\":100,\"Width\":620,\"Height\":710}");
    var entry = At().Load();
    Check(entry == new AppWindowPlacement.Entry(-700, 100, 620, 710), "legacy adaptive file loads without fixed dimensions");
    Check(At("org.test.demo").Load() == null && At(key: Guid.NewGuid()).Load() == null,
        "same package on a different identity and different case never inherit");
    var primary = new Rectangle(0, 40, 1920, 1040);
    var secondary = new Rectangle(-1600, 0, 1600, 900);
    var defaultWindow = new Rectangle(100, 100, 300, 550);
    Check(adaptive.Restore(entry, defaultWindow, new[] { primary, secondary }, 0) == saved,
        "unchanged left monitor restores negative position and adaptive dimensions");
    var fixedBounds = fixedMode.Restore(entry, defaultWindow, new[] { primary, secondary }, 0);
    Check(fixedBounds.Location == saved.Location && fixedBounds.Size == defaultWindow.Size,
        "fixed layout falls back to current size when the stored file predates fixed dimensions");
    var fixedSaved = new Rectangle(105, 145, 350, 470);
    fixedMode.Save(fixedSaved);
    var both = At().Load();
    Check(both == new AppWindowPlacement.Entry(105, 145, 620, 710, 350, 470),
        "moving fixed window preserves previous adaptive size");
    Check(fixedMode.Restore(both, defaultWindow, new[] { primary, secondary }, 0) == fixedSaved,
        "fixed layout restores its own dimensions");
    adaptive.Save(saved);
    Check(At().Load() == new AppWindowPlacement.Entry(-700, 100, 620, 710, 350, 470),
        "moving adaptive does not overwrite the fixed dimensions");
    var adaptiveAfterFixed = At("org.test.FixedFirst");
    At("org.test.FixedFirst", false).Save(new Rectangle(105, 145, 350, 470));
    Check(adaptiveAfterFixed.Load() == new AppWindowPlacement.Entry(105, 145, 0, 0, 350, 470),
        "first fixed launch does not store a resize for later adaptive launch");
    var fallback = adaptive.Restore(entry, defaultWindow, new[] { primary }, 0);
    Check(primary.Contains(fallback) && fallback.Size == saved.Size, "removed monitor restores to visible primary");
    var smallMonitor = new Rectangle(0, 40, 450, 510);
    Check(smallMonitor.Contains(adaptive.Restore(entry, defaultWindow, new[] { smallMonitor }, 0)),
        "adaptive geometry fits reduced work area");
    var fixedOversized = new AppWindowPlacement.Entry(-700, 100, 0, 0, 650, 710);
    fixedBounds = fixedMode.Restore(fixedOversized, defaultWindow, new[] { smallMonitor }, 0);
    Check(smallMonitor.Contains(fixedBounds), "oversized fixed desktop window clamps to current work area");
    Check(!AppWindowPlacement.IsVisibleNormalBounds(saved, new[] { primary }) &&
        !AppWindowPlacement.IsVisibleNormalBounds(new Rectangle(-32000, -32000, 620, 710), new[] { primary }),
        "offscreen coordinates and minimized sentinel should not be remembered");
    var mirror = AppWindowPlacement.CreateMirror(id, root);
    Check(AppWindowPlacement.CreateMirror(Guid.Empty, root) is null && At(":mirror") is null,
        "mirror needs a confirmed device and its key is not a valid standalone package");
    Check(mirror.Load() is null && mirror.Restore(null, defaultWindow, new[] { primary }, 0) == defaultWindow,
        "first mirror launch retains scrcpy's default position and dimensions");
    var tall = new Rectangle(-800, 80, 380, 680);
    mirror.Save(tall);
    var reopenedMirror = AppWindowPlacement.CreateMirror(id, root);
    Check(reopenedMirror.Restore(reopenedMirror.Load(), defaultWindow, new[] { primary, secondary }, 0) == tall,
        "the same paired device restores its mirror position and size");
    Check(!ReferenceEquals(reopenedMirror, mirror) && AppWindowPlacement.CreateMirror(Guid.NewGuid(), root).Load() is null &&
        At().Load() == new AppWindowPlacement.Entry(-700, 100, 620, 710, 350, 470),
        "another device and standalone apps do not inherit mirror bounds");
    Check(smallMonitor.Contains(reopenedMirror.Restore(reopenedMirror.Load(), defaultWindow, new[] { smallMonitor }, 0)),
        "mirror clamps the last bounds when a display is removed or shrinks");
    Check(Directory.GetFiles(root).Length == 3, "storage remains per identity and window kind without scratch leftovers");
    Console.WriteLine($"{passes} app placement checks passed");
}
finally
{
    foreach (string file in Directory.Exists(root) ? Directory.GetFiles(root) : Array.Empty<string>()) File.Delete(file);
    if (Directory.Exists(root)) Directory.Delete(root);
}
