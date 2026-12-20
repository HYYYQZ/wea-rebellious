namespace Wea.Notification.Service;

// SCM-facing adapter. The injected worker must be safe; this adapter alone
// provides neither service identity, IPC authentication nor bridge readiness.
internal sealed class ScmLifecycleAdapter : IDisposable
{
    internal const uint Stop = 1, Interrogate = 4, Shutdown = 5, NotImplemented = 120;
    internal const uint ServiceSpecificError = 1066, NotSupported = 50, WorkerError = 1;
    internal readonly record struct Status(HostStage Stage, uint Win32Error, uint SpecificError);
    private readonly ServiceControlCoordinator coordinator;
    private readonly Func<Status, bool> publish;
    private readonly uint initializationFailureCode;
    private Task<HostOutcome>? completion;
    private readonly object gate = new();

    internal ScmLifecycleAdapter(IBridgeWorker worker, Func<Status, bool> publish, TimeSpan startTimeout, TimeSpan stopTimeout, uint initializationFailureCode = WorkerError)
    {
        this.publish = publish ?? throw new ArgumentNullException(nameof(publish));
        if (initializationFailureCode == 0) throw new ArgumentOutOfRangeException(nameof(initializationFailureCode));
        this.initializationFailureCode = initializationFailureCode;
        coordinator = new ServiceControlCoordinator(worker, ReportStage, startTimeout, stopTimeout);
    }
    private void ReportStage(HostStage stage)
    {
        // WorkerLifecycle reports Stopped before returning its outcome. Defer
        // the final SCM status until the outcome and exit code are known.
        if (stage == HostStage.Stopped) return;
        if (!publish(new Status(stage, 0, 0))) throw new InvalidOperationException("SCM status report failed");
    }
    internal Task<HostOutcome> Start()
    {
        lock (gate) { return completion ??= RunAsync(); }
    }
    private async Task<HostOutcome> RunAsync()
    {
        HostOutcome result;
        try { result = await coordinator.Start().ConfigureAwait(false); }
        catch (Exception) { result = HostOutcome.StatusReportFailed; }
        // A still-running task must never be reported STOPPED. The future SCM
        // host must terminate the service process on this result.
        if (result == HostOutcome.Unsettled) return result;
        uint specific = result switch { HostOutcome.Stopped => 0, HostOutcome.InitializationFailed => initializationFailureCode, _ => WorkerError };
        try
        {
            if (!publish(new Status(HostStage.Stopped, specific == 0 ? 0 : ServiceSpecificError, specific))) return HostOutcome.StatusReportFailed;
        }
        catch (Exception) { return HostOutcome.StatusReportFailed; }
        return result;
    }
    // Does not wait for worker cancellation or cleanup on the SCM callback.
    internal uint HandleControl(uint code)
    {
        if (code == Stop || code == Shutdown) { coordinator.RequestStop(); return 0; }
        return code == Interrogate ? 0 : NotImplemented;
    }
    public void Dispose() => coordinator.Dispose();
}
