using System;
using System.Threading;
using System.Threading.Tasks;

namespace Wea.Core;

internal enum ClipboardOrigin { Unknown, UserCopy, WeaOrInputMethod }
internal readonly record struct ClipboardAutoMetadata(bool SensitiveOrExcluded, ClipboardOrigin Origin);

internal static class ClipboardAutoPublishFeedback
{
    public static void Report(bool matched, bool current, Action stop, Action<string> feedback)
    {
        if (!current) return;
        if (!matched) { stop(); feedback?.Invoke("手机当前没有匹配订阅；自动发送已关闭，手机结果未确认。"); }
        else feedback?.Invoke("自动内容已提交总线；手机结果待确认。");
    }
}

internal static class ClipboardAutoMetadataPolicy
{
    public static ClipboardAutoMetadata Inspect(bool excludeMonitorFormat, bool historyControlFormat, bool cloudControlFormat, string ownerProcess)
    {
        bool excluded = excludeMonitorFormat || historyControlFormat || cloudControlFormat;
        bool ownOrInput = String.Equals(ownerProcess, "WEA", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(ownerProcess, "scrcpy", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(ownerProcess, "ctfmon", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(ownerProcess, "TextInputHost", StringComparison.OrdinalIgnoreCase);
        return new ClipboardAutoMetadata(excluded, ownOrInput ? ClipboardOrigin.WeaOrInputMethod : ClipboardOrigin.Unknown);
    }
}

internal sealed class ClipboardAutoGate
{
    private readonly bool allowUnknown;
    public ClipboardAutoGate(bool allowUnknown = false) { this.allowUnknown = allowUnknown; }
    private readonly object gate = new();
    private bool enabled;
    private bool busy;
    private long generation;
    private uint lastSequence;
    private CancellationTokenSource active;

    public void Enable(uint sequence)
    {
        if (sequence == 0) throw new ArgumentException("A valid clipboard sequence is required.", nameof(sequence));
        CancellationTokenSource old;
        lock (gate) { old = active; enabled = true; generation++; lastSequence = sequence; }
        CancelSafely(old);
    }
    public void Disable() { CancellationTokenSource old; lock (gate) { enabled = false; generation++; old = active; } CancelSafely(old); }
    private static void CancelSafely(CancellationTokenSource value) { try { value?.Cancel(); } catch (ObjectDisposedException) { } }

    public async Task<bool> ObserveAsync(uint sequence, Func<bool> sessionReady, Func<ClipboardAutoMetadata> inspect,
        Func<byte[]> read, Func<uint> currentSequence, Func<byte[], CancellationToken, Task> publish, CancellationToken cancellationToken = default)
    {
        long captured;
        CancellationTokenSource operation;
        CancellationTokenSource superseded = null;
        lock (gate)
        {
            if (!enabled || sequence == 0 || sequence == lastSequence) return false;
            lastSequence = sequence;
            if (busy) { generation++; superseded = active; captured = 0; operation = null; }
            else { busy = true; captured = generation; operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); active = operation; }
        }
        if (operation is null) { CancelSafely(superseded); return false; }
        bool Current()
        {
            lock (gate) { if (!enabled || generation != captured || lastSequence != sequence) return false; }
            return !operation.IsCancellationRequested && currentSequence() == sequence && sessionReady();
        }
        try
        {
            if (!Current()) return false;
            ClipboardAutoMetadata metadata;
            try { metadata = inspect(); } catch (Exception) { return false; }
            if (metadata.SensitiveOrExcluded || metadata.Origin == ClipboardOrigin.WeaOrInputMethod || (!allowUnknown && metadata.Origin != ClipboardOrigin.UserCopy) || !Current()) return false;
            byte[] payload;
            try { payload = read(); } catch (Exception) { return false; }
            if (!Current()) return false;
            await publish(payload, operation.Token).ConfigureAwait(false);
            return Current();
        }
        finally { lock (gate) { busy = false; if (ReferenceEquals(active, operation)) active = null; } operation.Dispose(); }
    }
}
