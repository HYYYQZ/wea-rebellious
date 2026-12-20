namespace Wea.Notification;

// Share one gate per actual desktop sink across connections. A timeout cannot
// kill arbitrary callback code, so at most one unsettled probe is retained.
// The probe must be read-only, must not log notification data, and does not
// establish channel/device identity or prove a notification was displayed.
public sealed class HealthProbeGate
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Func<CancellationToken, Task<bool>> probe;
    private readonly TimeSpan timeout;
    private Task<bool>? pending;
    private CancellationTokenSource? pendingCancellation;
    private Task? pendingCancellationTask;

    public HealthProbeGate(Func<CancellationToken, Task<bool>> probe, TimeSpan? timeout = null)
    {
        this.probe = probe ?? throw new ArgumentNullException(nameof(probe));
        this.timeout = timeout ?? TimeSpan.FromSeconds(3);
        if (this.timeout < TimeSpan.FromMilliseconds(10) || this.timeout > TimeSpan.FromSeconds(30)) throw new ArgumentOutOfRangeException(nameof(timeout));
    }
    private void Reconcile()
    {
        if (pending is null || !pending.IsCompleted || (pendingCancellationTask is not null && !pendingCancellationTask.IsCompleted)) return;
        try { _ = pending.GetAwaiter().GetResult(); } catch (Exception) { }
        pendingCancellation?.Dispose(); pendingCancellation = null; pendingCancellationTask = null; pending = null;
        // Late results are deliberately discarded: a future ping needs a fresh probe.
    }
    private void CancelPending()
    {
        var source = pendingCancellation;
        if (source is null || pendingCancellationTask is not null) return;
        pendingCancellationTask = Task.Run(() => { try { source.Cancel(); } catch (Exception) { } });
    }
    public async Task<bool> CheckAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Reconcile();
            if (pending is not null) return false;
            cancellationToken.ThrowIfCancellationRequested();
            pendingCancellation = new CancellationTokenSource();
            var token = pendingCancellation.Token;
            // Isolate even a callback that blocks before returning a Task.
            pending = Task.Run(() => probe(token));
            try
            {
                bool result = await pending.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
                Reconcile();
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CancelPending(); Reconcile(); throw;
            }
            catch (Exception)
            {
                CancelPending(); Reconcile(); return false;
            }
        }
        finally { gate.Release(); }
    }
}
