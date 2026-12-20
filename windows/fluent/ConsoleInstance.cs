#nullable enable
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Wea.Fluent;

internal sealed class ConsoleInstance : IDisposable
{
    readonly Mutex mutex;
    readonly string eventName, sid;
    EventWaitHandle? wake;
    readonly int integrity;
    bool owns;

    internal ConsoleInstance(Guid fixtureScope = default)
    {
        using var identity = WindowsIdentity.GetCurrent();
        sid = identity.User?.Value ?? throw new InvalidOperationException("Windows user unavailable");
        // Local namespace is scoped to the Windows session. One owner across
        // integrity levels; only a peer at the same integrity can signal it.
        string scope = @"Local\WEA-Console-v1-" + sid + (fixtureScope == Guid.Empty ? "" : "-test-" + fixtureScope.ToString("N"));
        integrity = Integrity(identity.AccessToken);
        eventName = scope + "-wake-" + integrity;
        var handle = WithSecurity(sid, attributes => CreateMutexEx(ref attributes, scope, 0, 0x100001));
        mutex = new Mutex();
        mutex.SafeWaitHandle.Dispose();
        mutex.SafeWaitHandle = handle;
    }

    internal bool TryOwn()
    {
        if (owns) return true;
        try { owns = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { owns = true; }
        return owns;
    }

    internal WaitHandle CreateWake()
    {
        if (!owns) throw new InvalidOperationException();
        var handle = WithSecurity(sid, attributes => CreateEventEx(ref attributes, eventName, 0, 0x100002), integrity);
        wake = new EventWaitHandle(false, EventResetMode.AutoReset);
        wake.SafeWaitHandle.Dispose();
        wake.SafeWaitHandle = handle;
        return wake;
    }

    internal bool Signal()
    {
        using var handle = OpenEvent(2, false, eventName);
        return !handle.IsInvalid && SetEvent(handle);
    }

    internal void Dispose()
    {
        wake?.Dispose();
        if (owns) { owns = false; mutex.ReleaseMutex(); }
        mutex.Dispose();
    }
    void IDisposable.Dispose() => Dispose();

    static int Integrity(SafeAccessTokenHandle token)
    {
        GetTokenInformation(token, 25, IntPtr.Zero, 0, out int bytes);
        if (bytes <= 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        var buffer = Marshal.AllocHGlobal(bytes);
        try
        {
            if (!GetTokenInformation(token, 25, buffer, bytes, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var level = new SecurityIdentifier(Marshal.ReadIntPtr(buffer)).Value;
            return int.Parse(level.Substring(level.LastIndexOf('-') + 1), System.Globalization.CultureInfo.InvariantCulture);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    static SafeWaitHandle WithSecurity(string sid, Func<SecurityAttributes, SafeWaitHandle> create, int? eventIntegrity = null)
    {
        string acl = $"D:P(A;;GA;;;SY)(A;;GA;;;{sid})";
        if (eventIntegrity.HasValue) acl += $"S:(ML;;NW;;;S-1-16-{eventIntegrity.Value})";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(acl, 1, out var desc, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var result = create(new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = desc });
            if (!result.IsInvalid) return result;
            int error = Marshal.GetLastWin32Error();
            result.Dispose();
            throw new Win32Exception(error);
        }
        finally { LocalFree(desc); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SecurityAttributes { internal int Length; internal IntPtr Descriptor; internal int Inherit; }

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, IntPtr buffer, int size, out int needed);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision, out IntPtr descriptor, IntPtr size);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeWaitHandle CreateMutexEx(ref SecurityAttributes attributes, string name, uint flags, uint access);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeWaitHandle CreateEventEx(ref SecurityAttributes attributes, string name, uint flags, uint access);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeWaitHandle OpenEvent(uint access, bool inherit, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetEvent(SafeWaitHandle handle);
}
