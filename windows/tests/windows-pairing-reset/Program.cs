using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Wea.App;

var a = Guid.NewGuid();
var b = Guid.NewGuid();
var unrelated = Guid.NewGuid();
var fakeKeys = new HashSet<Guid> { a, unrelated };
bool hints = false;
var r = WindowsPairingReset.ClearCore(new[] { a, a, b, Guid.Empty }, () => true, ids =>
{
    Require(ids.SetEquals(new[] { a, b }), "deduplicate and reject empty identity");
    return hints = true;
}, fakeKeys.Remove);
Require(r.HintRemoved && r.DeletedCredentials == 1 && r.MissingCredentials == 1 && r.FailedCredentials == 0,
    "report exact successes and missing target");
Require(hints && fakeKeys.SetEquals(new[] { unrelated }), "unrelated credential retained");
r = WindowsPairingReset.ClearCore(new[] { a }, () => false, _ => throw new Exception(), _ => throw new Exception());
Require(r.Blocked && r.DeletedCredentials == 0 && !r.HintRemoved, "active preflight leaves both stores untouched");
r = WindowsPairingReset.ClearCore(new[] { a, b }, () => true, _ => throw new IOException(), id =>
    id == a ? throw new IOException() : false);
Require(r.HintFailed && r.FailedCredentials == 1 && r.MissingCredentials == 1,
    "partial store failures are reported and later keys are processed");
int steps = 0;
r = WindowsPairingReset.ClearCore(new[] { a, b }, () => steps++ < 2, _ => false, _ => true);
Require(r.Blocked && r.DeletedCredentials == 1, "guard change leaves later credentials untouched");

string p = Path.Combine(Path.GetTempPath(), "wea-offline-hint-fixture-" + Guid.NewGuid().ToString("N"));
try
{
    var ids = new HashSet<Guid> { a };
    Require(!WindowsPairingReset.RemoveMatchingHint(p, ids), "absent hint is idempotent");
    File.WriteAllBytes(p, b.ToByteArray().Concat(new byte[32]).ToArray());
    Require(!WindowsPairingReset.RemoveMatchingHint(p, ids) && File.Exists(p), "different profile hint is retained");
    File.WriteAllBytes(p, a.ToByteArray());
    try
    {
        WindowsPairingReset.RemoveMatchingHint(p, ids);
        throw new Exception("unrecognized format accepted");
    }
    catch (InvalidDataException) { }
    Require(File.Exists(p), "unrecognized hint retained");
    File.WriteAllBytes(p, a.ToByteArray().Concat(new byte[32]).ToArray());
    Require(WindowsPairingReset.RemoveMatchingHint(p, ids) && !File.Exists(p), "matching hint revoked by inspected handle");
}
finally { File.Delete(p); }

static void Require(bool value, string label)
{
    if (!value) throw new Exception(label);
    Console.WriteLine("PASS " + label);
}

namespace Wea.App
{
    internal static class ProtectedMqttBusCredentialStore
    {
        internal static T UseDeviceCredentialDeletion<T>(Func<Func<Guid, bool>, T> run) =>
            throw new Exception("The fixture must not access the actual credential store.");
    }
    internal static class UsbResumeHint
    {
        internal static string PathForCurrentUser() => throw new Exception("The fixture must not access the actual resume hint.");
    }
}
