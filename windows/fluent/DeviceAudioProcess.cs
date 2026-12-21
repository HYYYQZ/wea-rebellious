using System;
using System.Diagnostics;
using System.ComponentModel;

namespace Wea.App;

internal static class DeviceAudioRunPolicy
{
    internal static bool ShouldRun(bool currentSession, bool enabled, bool hasLiveWindow) =>
        currentSession && enabled && hasLiveWindow;
}
// Own only a child created by the checked audio launcher. Serialize registration,
// retirement and shutdown, including an in-flight start returning after close.
internal sealed class DeviceAudioProcess
{
    readonly object sync = new();
    Process child;
    bool closed;

    internal bool HasProcess
    {
        get { lock(sync) { ForgetExited(); return child != null; } }
    }

    void ForgetExited()
    {
        if (child == null) return;
        try { if (!child.HasExited) return; }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception) { return; }
        child.Dispose(); child = null;
    }

    internal bool Install(Process launched)
    {
        if (launched == null) throw new ArgumentNullException(nameof(launched));
        lock(sync)
        {
            ForgetExited();
            if (closed || child != null)
            {
                // The rejected child is ours as well; never affect an arbitrary PID.
                if (!ReferenceEquals(child, launched)) StopChild(launched);
                return false;
            }
            child = launched;
            ForgetExited();
            return child != null;
        }
    }

    static bool StopChild(Process p)
    {
        try { if (!p.HasExited) p.Kill(); if (!p.WaitForExit(1500)) return false; p.Dispose(); return true; }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception) { return false; }
    }

    internal bool Stop()
    {
        lock(sync)
        {
            ForgetExited();
            if (child == null) return true;
            if (!StopChild(child)) return false; // retain ownership; do not create a second capture
            child = null;
            return true;
        }
    }

    internal void Close()
    {
        lock(sync) { closed = true; Stop(); }
    }
}
