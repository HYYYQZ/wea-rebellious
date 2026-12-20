using System;
using System.IO;
using Wea.App;
using Wea.Core;

string root = Path.Combine(Path.GetTempPath(), "wea-pair-notes-" + Guid.NewGuid().ToString("N"));
var notes = new PairedDeviceNotes(root);
Guid a = Guid.NewGuid(), b = Guid.NewGuid();
int count = 0;
void Check(bool result, string what) {
    if (!result) throw new Exception(what);
    Console.WriteLine("PASS " + what); count++;
}
bool Rejects(Action action) {
    try { action(); return false; } catch (ArgumentException) { return true; }
}
try {
    notes.Save(a, "");
    Check(notes.Load(a) == "" && !Directory.Exists(root), "missing or blank note creates no file");
    notes.Save(a, "  米10测试 🧪  ");
    notes.Save(b, "另一条备注");
    Check(new PairedDeviceNotes(root).Load(a) == "米10测试 🧪" && notes.Load(b) == "另一条备注",
        "note persists per GUID, separate from display label");
    Check(Rejects(() => notes.Save(Guid.Empty, "invalid")), "unidentified note rejected");
    Check(Rejects(() => notes.Save(a, new string('x', 73))) &&
        Rejects(() => notes.Save(a, "line\nbreak")) &&
        Rejects(() => notes.Save(a, "abc\u202Edef")) &&
        Rejects(() => notes.Save(a, "\uD800")), "oversized note and unsafe characters rejected");
    Check(notes.Load(a) == "米10测试 🧪", "validation does not change old note");
    notes.Save(a, "改备注");
    Check(notes.Load(a) == "改备注" && Directory.GetFiles(root).Length == 2, "atomic update without leftover files");
    notes.Save(a, " ");
    Check(notes.Load(a) == "" && notes.Load(b) == "另一条备注", "blank removes only affected note");
    AdbDevice Row(string serial, string epoch, string state = "device") =>
        new() { Transport = serial, TransportId = epoch, State = state };
    var phone = Row("authorized-device", "41");
    var other = Row("same-model-other-device", "42");
    Check(PairedDeviceLookup.Resolve(new[] { phone, other }, phone.Transport, null) == phone,
        "confirmed transport resolves exact device");
    Check(PairedDeviceLookup.Resolve(new[] { phone, other }, null, null) == null,
        "online device alone does not identify a profile");
    Check(PairedDeviceLookup.Resolve(new[] { phone, other }, null, Row(phone.Transport, "39")) == null,
        "stale USB candidate epoch rejected");
    Check(PairedDeviceLookup.Resolve(new[] { phone, other }, null, Row(phone.Transport, "41")) == phone,
        "verified USB candidate matched by exact transport and epoch");
    Check(PairedDeviceLookup.Resolve(new[] { phone, Row(phone.Transport, "36", "offline") }, phone.Transport, null) == null &&
        PairedDeviceLookup.Resolve(new[] { phone, Row(other.Transport, "41") }, phone.Transport, null) == null,
        "duplicate serial or transport epoch rejected");
    Check(PairedDeviceLookup.Resolve(new[] { Row(phone.Transport, "41", "unauthorized") }, phone.Transport, null) == null,
        "unauthorized phone rejected");
    Console.WriteLine($"{count} paired-device settings checks passed");
} finally {
    foreach (var file in Directory.Exists(root) ? Directory.GetFiles(root) : Array.Empty<string>()) File.Delete(file);
    if (Directory.Exists(root)) Directory.Delete(root);
}
