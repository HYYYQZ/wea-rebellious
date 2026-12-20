using System;
using System.Threading;
using System.Threading.Tasks;
using Wea.Core;

static class ClipboardAutoProbe
{
    public static async Task<int> Run()
    {
        var gate = new ClipboardAutoGate();
        uint sequence = 10; bool ready = true; int reads = 0, sent = 0;
        ClipboardAutoMetadata metadata = new(false, ClipboardOrigin.UserCopy);
        Func<Task<bool>> observe = () => gate.ObserveAsync(sequence, () => ready, () => metadata,
            () => { reads++; return new byte[] { 1 }; }, () => sequence,
            (_, _) => { sent++; return Task.CompletedTask; });
        Check(!await observe() && reads == 0, "default disabled");
        gate.Enable(sequence);
        Check(!await observe() && reads == 0, "enabling never reads previous content");
        sequence++; Check(await observe() && reads == 1 && sent == 1, "new approved copy is delivered once");
        Check(!await observe() && sent == 1, "same sequence is not repeated");
        metadata = new(true, ClipboardOrigin.UserCopy); sequence++; Check(!await observe() && reads == 1, "sensitive excluded before reading");
        metadata = new(false, ClipboardOrigin.WeaOrInputMethod); sequence++; Check(!await observe() && reads == 1, "own or input method ignored");
        metadata = new(false, ClipboardOrigin.Unknown); sequence++; Check(!await observe() && reads == 1, "unknown origin denied");
        Check(ClipboardAutoMetadataPolicy.Inspect(false, false, false, "unverified-app").Origin == ClipboardOrigin.Unknown &&
            ClipboardAutoMetadataPolicy.Inspect(false, false, false, "scrcpy").Origin == ClipboardOrigin.WeaOrInputMethod &&
            ClipboardAutoMetadataPolicy.Inspect(false, false, false, "ctfmon").Origin == ClipboardOrigin.WeaOrInputMethod,
            "owner process alone never proves a user copy");
        Check(ClipboardAutoMetadataPolicy.Inspect(true, false, false, "unverified-app").SensitiveOrExcluded &&
            ClipboardAutoMetadataPolicy.Inspect(false, true, false, "unverified-app").SensitiveOrExcluded &&
            ClipboardAutoMetadataPolicy.Inspect(false, false, true, "unverified-app").SensitiveOrExcluded,
            "any advertised privacy control is rejected without reading its content");
        var globalGate = new ClipboardAutoGate(true); globalGate.Enable(20); uint globalSequence = 21; int globalReads = 0, globalSends = 0;
        var globalResult = await globalGate.ObserveAsync(globalSequence, () => true, () => ClipboardAutoMetadataPolicy.Inspect(false, false, false, "other"),
            () => { globalReads++; return new byte[] { 1 }; }, () => globalSequence, (_, _) => { globalSends++; return Task.CompletedTask; });
        Check(globalResult && globalReads == 1 && globalSends == 1, "explicit global mode accepts unmarked unknown writer without claiming user action");
        globalSequence++;
        Check(!await globalGate.ObserveAsync(globalSequence, () => true, () => ClipboardAutoMetadataPolicy.Inspect(true, false, false, "other"),
            () => { globalReads++; return new byte[] { 1 }; }, () => globalSequence, (_, _) => { globalSends++; return Task.CompletedTask; }) && globalReads == 1,
            "global mode never reads advertised exclusion");
        globalSequence++;
        Check(!await globalGate.ObserveAsync(globalSequence, () => true, () => throw new InvalidOperationException("clipboard busy"),
            () => { globalReads++; return new byte[] { 1 }; }, () => globalSequence, (_, _) => Task.CompletedTask), "clipboard inspection failure skips one event");
        globalSequence++;
        Check(!await globalGate.ObserveAsync(globalSequence, () => true, () => new(false, ClipboardOrigin.Unknown),
            () => throw new InvalidOperationException("unsupported or oversized"), () => globalSequence, (_, _) => Task.CompletedTask), "invalid clipboard payload skips one event");
        globalSequence++;
        Check(await globalGate.ObserveAsync(globalSequence, () => true, () => new(false, ClipboardOrigin.Unknown),
            () => new byte[] { 1 }, () => globalSequence, (_, _) => Task.CompletedTask), "next valid event is accepted without re-enabling");
        int stops = 0; string feedback = null;
        ClipboardAutoPublishFeedback.Report(false, true, () => stops++, value => feedback = value);
        Check(stops == 1 && feedback.Contains("没有匹配订阅"), "no matching subscribers stops auto and reports no receipt");
        feedback = null;
        ClipboardAutoPublishFeedback.Report(true, false, () => stops++, value => feedback = value);
        Check(stops == 1 && feedback == null, "old session cannot overwrite status");
        ClipboardAutoPublishFeedback.Report(true, true, () => stops++, value => feedback = value);
        Check(feedback.Contains("手机结果待确认"), "broker submission never claims phone delivery");
        metadata = new(false, ClipboardOrigin.UserCopy); ready = false; sequence++; Check(!await observe() && reads == 1, "no active subscriber avoids read");
        ready = true; gate.Disable(); sequence++; Check(!await observe(), "revoked session rejects copy");
        gate.Enable(sequence); Check(!await observe(), "re-enable never replays old copy");
        sequence++;
        Check(!await gate.ObserveAsync(sequence, () => true, () => metadata, () => { sequence++; return new byte[] { 1 }; }, () => sequence,
            (_, _) => { sent++; return Task.CompletedTask; }) && sent == 1, "changed sequence after reading prevents publish");
        sequence++;
        Check(!await gate.ObserveAsync(sequence, () => ready, () => { ready = false; return metadata; }, () => { reads++; return new byte[] { 1 }; }, () => sequence,
            (_, _) => { sent++; return Task.CompletedTask; }) && reads == 1, "device disconnect during metadata check prevents read");
        ready = true;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sequence++;
        var pending = gate.ObserveAsync(sequence, () => ready, () => metadata, () => new byte[] { 1 }, () => sequence,
            async (_, token) => { started.SetResult(); await finish.Task.WaitAsync(token); });
        await started.Task; sequence++;
        Check(!await observe(), "parallel copy does not accumulate");
        gate.Disable(); finish.SetResult(); try { await pending; throw new InvalidOperationException("in-flight operation was not cancelled"); } catch (OperationCanceledException) { }
        Console.WriteLine("PASS: 23 synthetic automatic clipboard gate checks");
        return 0;
    }
    private static void Check(bool value, string name) { if (!value) throw new InvalidOperationException(name); }
}
