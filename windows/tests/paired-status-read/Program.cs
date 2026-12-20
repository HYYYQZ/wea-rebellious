using System;
using System.Threading;
using System.Threading.Tasks;
using Wea.App;

static void Check(bool value, string name) {
    if (!value) throw new Exception(name);
    Console.WriteLine("PASS " + name);
}
var tcpFixture = new Wea.Core.AdbDevice { Transport = "192.0.2.5:5555", TransportId = "17", State = "device" };
var usbFixture = new Wea.Core.AdbDevice { Transport = "fixture-usb", TransportId = "18", State = "device" };
var offlineTcp = new Wea.Core.AdbDevice { Transport = tcpFixture.Transport, TransportId = "17", State = "offline" };
Check(Wea.Core.DeviceConnectionSelection.FindNetworkResumeCandidate(new[] { tcpFixture, usbFixture }, tcpFixture.Transport, "17") != null,
    "explicit authorized TCP candidate resolves exact endpoint and epoch");
Check(Wea.Core.DeviceConnectionSelection.FindNetworkResumeCandidate(new[] { tcpFixture }, tcpFixture.Transport, "19") == null,
    "changed epoch cannot inherit TCP binding");
Check(Wea.Core.DeviceConnectionSelection.FindNetworkResumeCandidate(new[] { tcpFixture, offlineTcp }, tcpFixture.Transport, "17") == null,
    "ambiguous TCP endpoint fails closed");
Check(Wea.Core.DeviceConnectionSelection.FindNetworkResumeCandidate(new[] { offlineTcp }, tcpFixture.Transport, "17") == null,
    "offline TCP endpoint does not qualify");
Check(Wea.Core.DeviceConnectionSelection.FindNetworkResumeCandidate(new[] { usbFixture }, usbFixture.Transport, "18") == null,
    "USB serial is never a TCP endpoint");
var ready = new object();
var notReady = new object();
int n = 0;
var simulatedPhoneSkew = TimeSpan.FromSeconds(6);
var statusWire = await PairedStatusRead.RequestWithClockMarginAsync(
    (wireLifetime, token) => Task.FromResult(wireLifetime > simulatedPhoneSkew && !token.IsCancellationRequested),
    CancellationToken.None);
Check(statusWire, "the original six-second phone skew does not expire a read-only status request");
using (var caller = new CancellationTokenSource()) {
    caller.Cancel();
    try {
        await PairedStatusRead.RequestWithClockMarginAsync((_, token) => Task.FromCanceled<bool>(token), caller.Token);
        Check(false, "caller cancellation must never be swallowed");
    } catch (OperationCanceledException) {
        Check(true, "caller cancellation remains cancellation, not a retryable timeout");
    }
}
var got = await PairedStatusRead.WaitAsync(() => true, _ => ++n switch {
    1 => Task.FromException<object>(new TimeoutException()),
    2 => Task.FromResult(notReady),
    _ => Task.FromResult(ready)
}, v => v == ready);
Check(got == ready && n == 3, "timeout and non-ready then ready");
n = 0;
got = await PairedStatusRead.WaitAsync(() => true, _ => {
    n++;
    return Task.FromException<object>(new TimeoutException());
}, v => v == ready);
Check(got == null && n == 3, "bounded at three timeouts");
n = 0;
got = await PairedStatusRead.WaitAsync(() => false, _ => {
    n++;
    return Task.FromResult(ready);
}, v => v == ready);
Check(got == null && n == 0, "stale session never queried");
bool current = true;
got = await PairedStatusRead.WaitAsync(() => current, _ => {
    current = false;
    return Task.FromResult(ready);
}, v => v == ready);
Check(got == null, "late reply discarded when session changes");
using var cts = new CancellationTokenSource();
try {
    await PairedStatusRead.WaitAsync(() => true, token => {
        cts.Cancel();
        return Task.FromResult(ready);
    }, v => true, cts.Token);
    throw new Exception("cancellation was accepted as success");
} catch (OperationCanceledException) {
    Check(true, "shutdown cancellation drops status");
}
try {
    n = 0;
    await PairedStatusRead.WaitAsync(() => true, _ => {
        n++;
        return Task.FromException<object>(new InvalidOperationException("invalid status"));
    }, v => true);
    throw new Exception("invalid status not propagated");
} catch (InvalidOperationException) {
    Check(n == 1, "invalid response is not retried");
}

int probes = 0;
Check(await PairedStatusRead.WaitForCommandsAsync(() => true, _ => Task.FromResult(++probes == 2),
    TimeSpan.FromSeconds(2), CancellationToken.None) && probes == 2, "waits for a late phone subscription");
probes = 0;
Check(!await PairedStatusRead.WaitForCommandsAsync(() => true, _ => { probes++; return Task.FromResult(false); },
    TimeSpan.Zero, CancellationToken.None) && probes == 1, "missing subscription is bounded");
current = true;
Check(!await PairedStatusRead.WaitForCommandsAsync(() => current, _ => {
    current = false;
    return Task.FromResult(true);
}, TimeSpan.FromSeconds(2), CancellationToken.None), "subscription discarded on selection change");
using var subscriberCancellation = new CancellationTokenSource();
try {
    await PairedStatusRead.WaitForCommandsAsync(() => true, _ => {
        subscriberCancellation.Cancel();
        return Task.FromResult(true);
    }, TimeSpan.FromSeconds(2), subscriberCancellation.Token);
    throw new Exception("cancelled subscription accepted");
} catch (OperationCanceledException) {
    Check(true, "shutdown cancellation discards subscription");
}

var profile = Guid.NewGuid();
var usb = new Wea.Core.AdbDevice { Transport = "paired-synthetic", TransportId = "17", State = "device" };
var other = new Wea.Core.AdbDevice { Transport = "different-synthetic", TransportId = "18", State = "device" };
var hint = UsbResumeHint.FromObserved(profile, usb.Transport, "17", new[] { usb, other }, "17");
Check(hint != null && hint.ProfileId == profile, "record only verified USB profile");
Check(UsbResumeHint.FromObserved(profile, usb.Transport, "17", new[] { usb, other }, "18") == null, "different USB transport is not recorded");
Check(UsbResumeHint.FromObserved(profile, usb.Transport, "16", new[] { usb, other }, "17") == null, "stale epoch is not recorded");
var moved = new Wea.Core.AdbDevice { Transport = usb.Transport, TransportId = "24", State = "device" };
Check(hint.FindCandidate(new[] { moved, other }, "24")?.TransportId == "24", "old USB identity can nominate new epoch");
Check(hint.FindCandidate(new[] { moved, other }, "18") == null, "different USB phone cannot nominate itself");
var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wea-usb-resume-" + Guid.NewGuid().ToString("N"));
var path = System.IO.Path.Combine(dir, "resume.dat");
try {
    Check(UsbResumeHint.Load(path) == null, "missing hint leaves manual flow available");
    hint.Save(path);
    Check(new System.IO.FileInfo(path).Length == 48 && UsbResumeHint.Load(path)?.FindCandidate(new[] { moved }, "24") != null,
        "saved hint round trips without raw serial or connection epoch");
    var replacement = UsbResumeHint.FromObserved(Guid.NewGuid(), other.Transport, "18", new[] { other }, "18");
    replacement.Save(path);
    Check(UsbResumeHint.Load(path)?.ProfileId == replacement.ProfileId, "replacement writes a complete snapshot");
    System.IO.File.WriteAllBytes(path, new byte[47]);
    Check(UsbResumeHint.Load(path) == null, "truncated hint ignored");
    System.IO.File.WriteAllBytes(path, new byte[49]);
    Check(UsbResumeHint.Load(path) == null, "oversized hint ignored");
} finally {
    if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
    if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir);
}

static Wea.Core.AdbPortMappingEntry Reverse(int remote=21883) => new("synthetic", "tcp:" + Wea.Core.MqttPortDefaults.AndroidPort, "tcp:" + remote);
var mappings = new System.Collections.Generic.List<Wea.Core.AdbPortMappingEntry> { Reverse() };
int creates = 0, removes = 0;
UsbResumeReverse OpenReverse() => UsbResumeReverse.OpenCore("synthetic", 21883, () => mappings,
    () => { creates++; mappings.Add(Reverse()); }, () => { removes++; mappings.Clear(); });
using (OpenReverse()) { }
Check(creates == 0 && removes == 0 && mappings.Count == 1, "borrow exact mapping without deleting it");
mappings.Clear();
using (OpenReverse()) {
    Check(creates == 1 && removes == 0 && mappings.Count == 1, "create only a missing exact mapping");
}
Check(removes == 1 && mappings.Count == 0, "release only mapping created here");
using (OpenReverse()) {
    mappings.Clear();
    mappings.Add(Reverse(21999));
}
Check(removes == 1 && mappings[0].RemoteEndpoint == "tcp:21999", "do not remove a changed endpoint");
try {
    using var blocked = OpenReverse();
    throw new Exception("existing conflict was overridden");
} catch (InvalidOperationException) {
    Check(creates == 2 && removes == 1, "leave conflicting existing mapping untouched");
}

mappings.Clear();
try {
    using var unknown = UsbResumeReverse.OpenCore("synthetic", 21883, () => mappings,
        () => { mappings.Add(Reverse()); throw new TimeoutException(); }, () => { removes++; mappings.Clear(); });
    throw new Exception("unknown creation acknowledgement was accepted");
} catch (TimeoutException) {
    Check(mappings.Count == 1 && removes == 1, "unknown create receipt never claims ownership or deletes");
}
mappings.Clear();
bool disconnected = false;
using (UsbResumeReverse.OpenCore("synthetic", 21883, () => disconnected ? throw new System.IO.IOException() : mappings,
    () => mappings.Add(Reverse()), () => { removes++; mappings.Clear(); })) {
    disconnected = true;
}
Check(removes == 1 && mappings.Count == 1, "disconnect never falls back to deleting by serial");

var legacyOnly = Reverse(21999);
mappings.Clear(); mappings.Add(legacyOnly);
int v2 = Wea.Core.MqttPortDefaults.PairedDesktopAndroidPort;
var v2Entry = new Wea.Core.AdbPortMappingEntry("synthetic","tcp:"+v2,"tcp:21883");
using (UsbResumeReverse.OpenCore("synthetic",21883,()=>mappings,
    ()=>mappings.Add(v2Entry),()=>mappings.Remove(v2Entry),v2)) {
    Check(mappings.Count==2,"new desktop mapping uses dedicated Android port without replacing legacy");
}
Check(mappings.Count==1 && ReferenceEquals(mappings[0],legacyOnly),"new desktop cleanup leaves legacy reverse unchanged");
var cardSelection = new Wea.Core.DeviceConnectionSelection();
cardSelection.Update(new[] { other }, allowSingletonSelection: false);
Check(cardSelection.SelectedDevice == null, "remembered card does not adopt a different single online phone");
cardSelection.Update(new[] { usb }, allowSingletonSelection: false);
Check(cardSelection.SelectedDevice == null, "a matching USB address is not selected until the authenticated recovery path selects it");
Check(cardSelection.Select(usb.Transport, usb.TransportId), "the exact authenticated epoch can become current");
cardSelection.Update(new[] { moved, other }, allowSingletonSelection: false);
Check(cardSelection.SelectedDevice == null, "new epoch does not reuse the former card binding");
cardSelection.Update(new[] { moved }, allowSingletonSelection: false);
Check(cardSelection.SelectedDevice == null, "reconnected sole phone still waits for authentication");
cardSelection.Update(new[] { other });
Check(cardSelection.SelectedDevice?.Transport == other.Transport, "empty setup still preselects a sole available candidate");
var attempts = new UsbRecoveryAttempts();
Check(attempts.TryBegin("17", 100) && !attempts.TryBegin("17", 19999), "cold start tries immediately with backoff");
Check(attempts.TryBegin("17", 20100) && attempts.TryBegin("17", 40100) && !attempts.TryBegin("17", 90000),
    "same transport is limited to three tries");
Check(attempts.TryBegin("18", 90000), "new connection epoch gets an immediate retry");
attempts.DeviceAbsent();
Check(attempts.TryBegin("18", 90001), "device departure ends the old retry cycle");

Check(UsbRecoveryAttempts.HasCurrentTransport(new[] { usb, other }, usb.Transport, usb.TransportId), "current USB session is kept");
Check(!UsbRecoveryAttempts.HasCurrentTransport(new[] { moved, other }, usb.Transport, usb.TransportId), "replug with a new epoch retires old session");
Check(!UsbRecoveryAttempts.HasCurrentTransport(Array.Empty<Wea.Core.AdbDevice>(), usb.Transport, usb.TransportId), "known inventory without USB proves disconnection");
Check(UsbRecoveryAttempts.HasCurrentTransport(null, usb.Transport, usb.TransportId), "an unknown list is not disconnection evidence");
