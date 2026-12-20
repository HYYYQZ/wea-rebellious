using System.Runtime.InteropServices;

namespace Wea.Notification.Service;

// Fail-closed SCM bootstrap prototype. No service installation, data access,
// device operations, listeners, notifier or control channel is implemented.
internal static class Program
{
    private const string ServiceName = "WeaNotificationBridge";
    private const uint ServiceWin32OwnProcess = 0x10, ServiceStopped = 1, ServiceStartPending = 2;
    private const uint ErrorServiceSpecificError = 1066, ErrorNotSupported = 50, ErrorCallNotImplemented = 120;
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void ServiceMainDelegate(uint argumentCount, IntPtr arguments);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint HandlerDelegate(uint control, uint eventType, IntPtr eventData, IntPtr context);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServiceTableEntry
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string? Name;
        [MarshalAs(UnmanagedType.FunctionPtr)] public ServiceMainDelegate? ServiceMain;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct ServiceStatus
    {
        public uint Type, State, Accepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }
    [DllImport("advapi32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceCtrlDispatcherW([In] ServiceTableEntry[] table);
    [DllImport("advapi32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern IntPtr RegisterServiceCtrlHandlerExW(string name, HandlerDelegate handler, IntPtr context);
    [DllImport("advapi32.dll", SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetServiceStatus(IntPtr handle, ref ServiceStatus status);

    // Static delegates remain rooted for the full SCM dispatcher lifetime.
    private static readonly ServiceMainDelegate MainCallback = OnServiceMain;
    private static readonly HandlerDelegate HandlerCallback = OnControl;
    private static ScmLifecycleAdapter? active;
    private static uint OnControl(uint control, uint eventType, IntPtr eventData, IntPtr context) { try { return Volatile.Read(ref active)?.HandleControl(control) ?? ErrorCallNotImplemented; } catch (Exception) { return 1061; /* ERROR_SERVICE_CANNOT_ACCEPT_CTRL */ } }

    internal static ServiceStatus Pending() => new() { Type = ServiceWin32OwnProcess, State = ServiceStartPending, CheckPoint = 1, WaitHint = 5000 };
    internal static ServiceStatus NotReady() => new() { Type = ServiceWin32OwnProcess, State = ServiceStopped, Win32ExitCode = ErrorServiceSpecificError, ServiceSpecificExitCode = ErrorNotSupported };
    // Refuse RUNNING until a reviewed, authenticated and functioning worker exists.
    internal static bool FailClosedBootstrap(Func<ServiceStatus, bool> report)
    {
        if (!report(Pending())) return false;
        return report(NotReady());
    }
    private static void OnServiceMain(uint count, IntPtr arguments)
    {
        IntPtr statusHandle = RegisterServiceCtrlHandlerExW(ServiceName, HandlerCallback, IntPtr.Zero);
        if (statusHandle == IntPtr.Zero) return;
        // No real worker is registered: initialization fails closed. The SCM
        // service state is distinct from notification bridge readiness.
        using var host = new ScmLifecycleAdapter(new UnavailableWorker(), value => {
            var status = MapStatus(value);
            return SetServiceStatus(statusHandle, ref status);
        }, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), ScmLifecycleAdapter.NotSupported);
        Volatile.Write(ref active, host);
        try { var outcome = host.Start().GetAwaiter().GetResult(); if (MustTerminateProcess(outcome)) Environment.Exit(1); }
        catch (Exception) { /* never throw across the unmanaged callback */ }
        finally { Volatile.Write(ref active, null); }
    }
    internal static bool MustTerminateProcess(HostOutcome result) => result == HostOutcome.Unsettled;
    private sealed class UnavailableWorker : IBridgeWorker
    {
        public Task InitializeAsync(CancellationToken token) => Task.FromException(new NotSupportedException());
        public Task RunAsync(CancellationToken token) => Task.FromException(new NotSupportedException());
        public Task StopAsync(CancellationToken token) => Task.CompletedTask;
    }
    internal static ServiceStatus MapStatus(ScmLifecycleAdapter.Status value)
    {
        const uint running = 4, stopping = 3, acceptStopAndShutdown = 0x5;
        return value.Stage switch {
            HostStage.StartPending => Pending(),
            HostStage.Running => new ServiceStatus { Type=ServiceWin32OwnProcess, State=running, Accepted=acceptStopAndShutdown },
            HostStage.StopPending => new ServiceStatus { Type=ServiceWin32OwnProcess, State=stopping, CheckPoint=1, WaitHint=5000 },
            HostStage.Stopped => new ServiceStatus { Type=ServiceWin32OwnProcess, State=ServiceStopped, Win32ExitCode=value.Win32Error, ServiceSpecificExitCode=value.SpecificError },
            _ => throw new ArgumentOutOfRangeException(nameof(value))
        };
    }
    internal static int ConnectDispatcher()
    {
        var table = new[] { new ServiceTableEntry { Name = ServiceName, ServiceMain = MainCallback }, new ServiceTableEntry() };
        return StartServiceCtrlDispatcherW(table) ? 0 : Marshal.GetLastWin32Error();
    }
    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--self-test")
        {
            var states = new List<ServiceStatus>();
            bool result = FailClosedBootstrap(s => { states.Add(s); return true; });
            int firstCalls = 0, secondCalls = 0;
            bool firstFails = !FailClosedBootstrap(_ => { firstCalls++; return false; });
            bool secondFails = !FailClosedBootstrap(_ => { secondCalls++; return secondCalls == 1; });
            bool valid = result && firstFails && firstCalls == 1 && secondFails && secondCalls == 2 && states.Count == 2 &&
                states[0].State == ServiceStartPending && states[0].Accepted == 0 && states[0].CheckPoint == 1 &&
                states[1].State == ServiceStopped && states[1].Accepted == 0 && states[1].CheckPoint == 0 &&
                states[1].Win32ExitCode == ErrorServiceSpecificError && states[1].ServiceSpecificExitCode == ErrorNotSupported;
            var mapped = new List<ServiceStatus>();
            using (var host = new ScmLifecycleAdapter(new UnavailableWorker(), value => { mapped.Add(MapStatus(value)); return true; }, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), ScmLifecycleAdapter.NotSupported))
            {
                var outcome = host.Start().GetAwaiter().GetResult();
                valid &= outcome == HostOutcome.InitializationFailed && mapped.Count >= 2 && mapped[0].State == ServiceStartPending &&
                    !mapped.Any(s => s.State == 4) && mapped[^1].State == ServiceStopped && mapped[^1].Win32ExitCode == ErrorServiceSpecificError && mapped[^1].ServiceSpecificExitCode == ErrorNotSupported;
            }
            valid &= MustTerminateProcess(HostOutcome.Unsettled) && !MustTerminateProcess(HostOutcome.Stopped) && !MustTerminateProcess(HostOutcome.InitializationFailed);
            var runningMap = MapStatus(new ScmLifecycleAdapter.Status(HostStage.Running,0,0));
            var stoppingMap = MapStatus(new ScmLifecycleAdapter.Status(HostStage.StopPending,0,0));
            var failureMap = MapStatus(new ScmLifecycleAdapter.Status(HostStage.Stopped,1066,50));
            valid &= runningMap.State == 4 && runningMap.Accepted == 5 && runningMap.CheckPoint == 0 &&
                stoppingMap.State == 3 && stoppingMap.Accepted == 0 && stoppingMap.CheckPoint == 1 && stoppingMap.WaitHint == 5000 &&
                failureMap.State == 1 && failureMap.Accepted == 0 && failureMap.Win32ExitCode == 1066 && failureMap.ServiceSpecificExitCode == 50;
            Console.WriteLine(valid ? "PASS: service host fails closed without worker" : "FAIL: invalid bootstrap states");
            return valid ? 0 : 1;
        }
        if (args.Length == 1 && args[0] == "--probe-dispatcher")
        {
            // ERROR_FAILED_SERVICE_CONTROLLER_CONNECT means not launched by SCM.
            int code = ConnectDispatcher();
            Console.WriteLine(code == 1063 ? "PASS: unregistered console launch rejected by SCM" : "FAIL: unexpected dispatcher response");
            return code == 1063 ? 0 : 1;
        }
        if (args.Length != 0) return 2;
        return ConnectDispatcher();
    }
}
