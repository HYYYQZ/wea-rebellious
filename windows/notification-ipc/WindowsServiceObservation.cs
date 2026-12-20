using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Wea.Notification.Ipc;

public enum NativeServiceState : uint { Stopped=1, StartPending=2, StopPending=3, Running=4, ContinuePending=5, PausePending=6, Paused=7 }
public sealed record ServiceObservation(NativeServiceState State, uint ProcessId, uint ServiceType);

// Raw SCM configuration can contain sensitive command-line arguments. Never
// log or persist these values. A matching path is NOT proof of service trust.
public sealed record ServiceConfigurationObservation(uint ServiceType, uint StartType, uint ErrorControl, string BinaryCommandLine, string AccountName)
{
    public override string ToString() => "ServiceConfigurationObservation([redacted])";
}
// Read-only primitives, NOT a server authentication implementation. A future
// verifier must bind SCM ownership, image identity, process lifetime and pipe
// handle without PID reuse races before any sensitive data is exchanged.
public static class WindowsServiceObservation
{
    private const uint ScManagerConnect = 1, ServiceQueryStatus = 4, ErrorServiceDoesNotExist = 1060;
    private sealed class SafeScHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeScHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint Type, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint, ProcessId, ServiceFlags;
    }
    [DllImport("advapi32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern SafeScHandle OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);
    [DllImport("advapi32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern SafeScHandle OpenServiceW(SafeScHandle manager, string serviceName, uint desiredAccess);
    [DllImport("advapi32.dll", SetLastError=true)]
    private static extern bool QueryServiceStatusEx(SafeScHandle service, int infoLevel, out ServiceStatusProcess status, int bufferSize, out int bytesNeeded);
    [StructLayout(LayoutKind.Sequential)]
    private struct QueryServiceConfig
    {
        public uint ServiceType, StartType, ErrorControl;
        public IntPtr BinaryPathName, LoadOrderGroup;
        public uint TagId;
        public IntPtr Dependencies, ServiceStartName, DisplayName;
    }
    [DllImport("advapi32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern bool QueryServiceConfigW(SafeScHandle service, IntPtr config, uint bufferSize, out uint bytesNeeded);
    [DllImport("advapi32.dll", SetLastError=true)]
    private static extern bool CloseServiceHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    // Null means SCM explicitly reported service-does-not-exist; access denied,
    // malformed names, SCM failure and other errors are not converted to absent.
    public static ServiceObservation? Query(string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName) || serviceName.Length > 256 || serviceName.Contains('\\') || serviceName.Contains('/'))
            throw new ArgumentException("Invalid Windows service name", nameof(serviceName));
        using var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        using var service = OpenServiceW(manager, serviceName, ServiceQueryStatus);
        if (service.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            if (error == ErrorServiceDoesNotExist) return null;
            throw new Win32Exception(error);
        }
        if (!QueryServiceStatusEx(service, 0, out var status, Marshal.SizeOf<ServiceStatusProcess>(), out int bytes))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (bytes < Marshal.SizeOf<ServiceStatusProcess>()) throw new InvalidDataException("Short SCM status response");
        if (!Enum.IsDefined(typeof(NativeServiceState), status.CurrentState)) throw new InvalidDataException("Unknown service state");
        return new ServiceObservation((NativeServiceState)status.CurrentState, status.ProcessId, status.Type);
    }

    // Does not start/stop/configure services or interpret/trust the binary path.
    // Null means absent only; permission errors and races propagate as errors.
    public static ServiceConfigurationObservation? QueryConfiguration(string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName) || serviceName.Length > 256 || serviceName.Contains('\\') || serviceName.Contains('/'))
            throw new ArgumentException("Invalid Windows service name", nameof(serviceName));
        using var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        using var service = OpenServiceW(manager, serviceName, 1); // SERVICE_QUERY_CONFIG only
        if (service.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            if (error == ErrorServiceDoesNotExist) return null;
            throw new Win32Exception(error);
        }
        bool ok = QueryServiceConfigW(service, IntPtr.Zero, 0, out uint required);
        int firstError = ok ? 0 : Marshal.GetLastWin32Error();
        if (ok) throw new InvalidDataException("SCM returned unexpected empty-buffer success");
        if (firstError != 122) throw new Win32Exception(firstError);
        if (required < Marshal.SizeOf<QueryServiceConfig>() || required > 65536) throw new InvalidDataException("SCM configuration length invalid");
        IntPtr buffer = Marshal.AllocHGlobal((int)required);
        try
        {
            if (!QueryServiceConfigW(service, buffer, required, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
            var config = Marshal.PtrToStructure<QueryServiceConfig>(buffer);
            return new ServiceConfigurationObservation(config.ServiceType, config.StartType, config.ErrorControl,
                ReadBoundedUnicode(buffer, required, config.BinaryPathName), ReadBoundedUnicode(buffer, required, config.ServiceStartName));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static string ReadBoundedUnicode(IntPtr buffer, uint length, IntPtr pointer)
    {
        if (pointer == IntPtr.Zero) return string.Empty;
        long offset = pointer.ToInt64() - buffer.ToInt64();
        if (offset < 0 || offset >= length || (offset & 1) != 0) throw new InvalidDataException("SCM string pointer invalid");
        int count = checked((int)((length - offset) / 2));
        for (int i = 0; i < count; i++) if (Marshal.ReadInt16(pointer, i * 2) == 0) return Marshal.PtrToStringUni(pointer, i) ?? string.Empty;
        throw new InvalidDataException("SCM string was not terminated");
    }
    public static uint PipeServerProcessId(NamedPipeClientStream client)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (!client.IsConnected) throw new InvalidOperationException("Pipe is not connected");
        if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out var pid)) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (pid == 0) throw new InvalidDataException("Invalid pipe server process ID");
        return pid;
    }
}
