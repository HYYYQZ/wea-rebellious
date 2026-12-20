namespace Wea.Notification.Service;

// This abstraction is not connected to the SCM entry point. It is exercised
// only with synthetic workers until transport and authorization are reviewed.
internal interface IBridgeWorker
{
    Task InitializeAsync(CancellationToken cancellationToken);
    Task RunAsync(CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
}
internal enum HostStage { StartPending, Running, StopPending, Stopped }
internal enum HostOutcome { Stopped, InitializationFailed, WorkerFailed, Unsettled, StatusReportFailed }

internal static class WorkerLifecycle
{
    // HostStage.Running describes the service worker only; it never certifies
    // device authentication or successful desktop notification delivery.
    internal static async Task<HostOutcome> RunAsync(IBridgeWorker worker, Action<HostStage> report, TimeSpan startTimeout, TimeSpan stopTimeout, CancellationToken stopRequested)
    {
        ArgumentNullException.ThrowIfNull(worker); ArgumentNullException.ThrowIfNull(report);
        if (startTimeout <= TimeSpan.Zero || startTimeout > TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(startTimeout));
        if (stopTimeout <= TimeSpan.Zero || stopTimeout > TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(stopTimeout));
        bool reportingFailed = false;
        bool Report(HostStage stage) { try { report(stage); return true; } catch (Exception) { reportingFailed = true; return false; } }
        if (!Report(HostStage.StartPending)) return HostOutcome.StatusReportFailed;
        if (stopRequested.IsCancellationRequested)
        {
            Report(HostStage.StopPending); Report(HostStage.Stopped);
            return reportingFailed ? HostOutcome.StatusReportFailed : HostOutcome.Stopped;
        }
        var workerCancellation = new CancellationTokenSource();
        Task? cancelTask = null;
        Task CancelWorker() => cancelTask ??= Task.Run(() => { try { workerCancellation.Cancel(); } catch (Exception) { } });
        Task? run = null;
        HostOutcome outcome = HostOutcome.Stopped;
        bool initializationFinished = false, unsettled = false;
        try
        {
            // Invoke foreign worker code on a pool thread, so synchronous blocking
            // cannot trap the service-control thread. It still cannot be killed.
            var initialization = Task.Run(() => worker.InitializeAsync(workerCancellation.Token));
            try { await initialization.WaitAsync(startTimeout, stopRequested).ConfigureAwait(false); initializationFinished = true; }
            catch (Exception e)
            {
                _ = CancelWorker();
                if (!initialization.IsCompleted) { unsettled = true; _ = initialization.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default); Report(HostStage.StopPending); return HostOutcome.Unsettled; }
                initializationFinished = true;
                outcome = e is OperationCanceledException && stopRequested.IsCancellationRequested ? HostOutcome.Stopped : HostOutcome.InitializationFailed;
            }
            if (outcome == HostOutcome.Stopped && !stopRequested.IsCancellationRequested)
            {
                run = Task.Run(() => worker.RunAsync(workerCancellation.Token));
                if (run.IsCompleted) outcome = HostOutcome.WorkerFailed;
                else if (!Report(HostStage.Running)) outcome = HostOutcome.StatusReportFailed;
                else
                {
                    try { await run.WaitAsync(stopRequested).ConfigureAwait(false); outcome = HostOutcome.WorkerFailed; }
                    catch (OperationCanceledException) when (stopRequested.IsCancellationRequested) { }
                    catch (Exception) { outcome = HostOutcome.WorkerFailed; }
                }
            }
            Report(HostStage.StopPending); var cancellation = CancelWorker();
            if (initializationFinished)
            {
                var cleanupCancellation = new CancellationTokenSource();
                var cleanup = Task.Run(() => worker.StopAsync(cleanupCancellation.Token));
                static async Task<bool> Completed(Task task, bool expectedCancel)
                {
                    try { await task.ConfigureAwait(false); return true; }
                    catch (OperationCanceledException) when (expectedCancel) { return true; }
                    catch (Exception) { return false; }
                }
                var runCompletion = run == null ? Task.FromResult(true) : Completed(run, stopRequested.IsCancellationRequested || outcome == HostOutcome.StatusReportFailed);
                try
                {
                    var results = await Task.WhenAll(Completed(cleanup, false), runCompletion, Completed(cancellation, false)).WaitAsync(stopTimeout).ConfigureAwait(false);
                    cleanupCancellation.Dispose();
                    if (!results[0]) { unsettled = true; return HostOutcome.Unsettled; } // cleanup failure is not a confirmed stop
                    if (!results[1] || !results[2]) outcome = HostOutcome.WorkerFailed;
                }
                catch (TimeoutException)
                {
                    _ = Task.Run(() => { try { cleanupCancellation.Cancel(); } catch (Exception) { } });
                    unsettled = true; return HostOutcome.Unsettled; // no false STOPPED while work remains
                }
            }
            if (!Report(HostStage.Stopped)) return HostOutcome.StatusReportFailed;
            return reportingFailed ? HostOutcome.StatusReportFailed : outcome;
        }
        finally
        {
            // A timed-out task can still use this token; don't dispose the source
            // until workers really finish. The SCM host must terminate itself.
            if (!unsettled && initializationFinished && (run == null || run.IsCompleted)) workerCancellation.Dispose();
        }
    }
}
