namespace Wea.Notification.Service;

// Testable control adapter, not wired to SCM. The caller must translate real
// SCM signals, own the process, and treat Unsettled as an abnormal process exit.
internal sealed class ServiceControlCoordinator : IDisposable
{
    private readonly object gate = new();
    private readonly IBridgeWorker worker;
    private readonly Action<HostStage> report;
    private readonly TimeSpan startTimeout, stopTimeout;
    private readonly CancellationTokenSource stop = new();
    private Task<HostOutcome>? completion;
    private Task? cancellation;
    private bool stopRequested, disposed;

    internal ServiceControlCoordinator(IBridgeWorker worker, Action<HostStage> report, TimeSpan startTimeout, TimeSpan stopTimeout)
    {
        this.worker = worker ?? throw new ArgumentNullException(nameof(worker));
        this.report = report ?? throw new ArgumentNullException(nameof(report));
        if (startTimeout <= TimeSpan.Zero || startTimeout > TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(startTimeout));
        if (stopTimeout <= TimeSpan.Zero || stopTimeout > TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(stopTimeout));
        this.startTimeout = startTimeout; this.stopTimeout = stopTimeout;
    }
    internal Task<HostOutcome> Start()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (completion is not null) return completion;
            // If STOP arrived before START, cancel before scheduling any worker.
            if (stopRequested && !stop.IsCancellationRequested) stop.Cancel();
            completion = Task.Run(() => WorkerLifecycle.RunAsync(worker, report, startTimeout, stopTimeout, stop.Token));
            return completion;
        }
    }
    internal void RequestStop()
    {
        lock (gate)
        {
            if (disposed || stopRequested) return;
            stopRequested = true;
            // A service-control callback must not wait for worker callbacks.
            cancellation = Task.Run(() => { try { stop.Cancel(); } catch (Exception) { } });
        }
    }
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            if (!stopRequested)
            {
                stopRequested = true;
                cancellation = Task.Run(() => { try { stop.Cancel(); } catch (Exception) { } });
            }
            disposed = true;
            // Cancel and lifecycle completion can race. Dispose only after both.
            var finished = Task.WhenAll(completion ?? Task.FromResult(HostOutcome.Stopped), cancellation ?? Task.CompletedTask);
            _ = finished.ContinueWith(t => { _ = t.Exception; stop.Dispose(); }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
