using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Wea.Core;

namespace Wea.App;

public partial class MainWindow
{
    sealed record ScreenWindow(CardNotificationTarget Target, Process Child);
    readonly List<ScreenWindow> screenWindows = new();
    DispatcherTimer screenOffTimer;
    Process screenOffKeeper;
    CardNotificationTarget screenOffOwner;
    bool screenOffBusy;
    string screenOffMessage;
    CardNotificationTarget screenOffAttempted;
    readonly NotificationLaunchConsent screenOffPreference = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WEA", "screen-off-v1"));

    static bool SameScreenDevice(CardNotificationTarget a, CardNotificationTarget b) =>
        a != null && b != null && a.DeviceId == b.DeviceId && a.Epoch == b.Epoch && a.Transport == b.Transport && ReferenceEquals(a.Connection, b.Connection);

    internal static void ObserveNotificationScreenWindow(Guid device, string transport, string epoch, object connection, Process opened)
    {
        var app = Application.Current;
        if (app == null || app.Dispatcher.HasShutdownStarted) return;
        app.Dispatcher.Invoke(() =>
        {
            if (app.MainWindow is not MainWindow main || main.exiting || main.readOnlyDeviceRefresh) return;
            var target = main.GetAuthenticatedDeviceTarget(null);
            if (target != null && target.DeviceId == device && target.Transport == transport &&
                target.Epoch == epoch && ReferenceEquals(target.Connection, connection)) main.ObserveScreenWindow(target, opened);
        });
    }

    void ObserveScreenWindow(CardNotificationTarget target, Process opened)
    {
        Process held = null;
        try
        {
            held = Process.GetProcessById(opened.Id);
            _ = held.SafeHandle;
            if (held.StartTime != opened.StartTime || Dispatcher.HasShutdownStarted) return;
            var registered = held;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (exiting) { registered.Dispose(); return; }
                screenWindows.Add(new ScreenWindow(target, registered));
                KickDeviceAudio();
                screenOffTimer ??= new DispatcherTimer(DispatcherPriority.Background)
                    { Interval = TimeSpan.FromSeconds(2) };
                if (!screenOffTimer.IsEnabled)
                {
                    screenOffTimer.Tick -= CheckScreenOff;
                    screenOffTimer.Tick += CheckScreenOff;
                    screenOffTimer.Start();
                }
                DrawScreenOff();
            }));
            held = null;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception) { }
        finally { held?.Dispose(); }
    }

    static bool OwnWindowExists(ScreenWindow candidate)
    {
        try { candidate.Child.Refresh(); return !candidate.Child.HasExited && candidate.Child.MainWindowHandle != IntPtr.Zero; }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    bool HasWindow(CardNotificationTarget target) =>
        screenWindows.Any(window => SameScreenDevice(target, window.Target) && OwnWindowExists(window));

    void DrawScreenOff()
    {
        if (deviceCard == null) return;
        var target = GetAuthenticatedCardTarget();
        bool selectedMode = screenOffKeeper != null && SameScreenDevice(target, screenOffOwner);
        screenOffPreference.Select(target?.DeviceId ?? Guid.Empty);
        deviceCard.UpdateScreenOff(screenOffPreference.Allows(target?.DeviceId ?? Guid.Empty), selectedMode,
            target != null && !readOnlyDeviceRefresh && !screenOffBusy, screenOffBusy, screenOffMessage);
    }

    async void CheckScreenOff(object sender, EventArgs e)
    {
        for (int i=screenWindows.Count-1;i>=0;i--)
        {
            if (!screenWindows[i].Child.HasExited) continue;
            screenWindows[i].Child.Dispose();
            screenWindows.RemoveAt(i);
        }
        var current = GetAuthenticatedDeviceTarget(null);
        if (!SameScreenDevice(screenOffAttempted, current) || !screenWindows.Any(w => SameScreenDevice(w.Target, current)))
            screenOffAttempted = null;
        screenOffPreference.Select(current?.DeviceId ?? Guid.Empty);
        if (!screenOffBusy && screenOffKeeper != null)
        {
            // The window may temporarily have no HWND during a user-initiated reopen.
            // Retain only for a live tracked process on the original authenticated session.
            if (screenOffKeeper.HasExited || !SameScreenDevice(current,screenOffOwner) ||
                !screenWindows.Any(w=>SameScreenDevice(screenOffOwner,w.Target))) await StopCardScreenOffAsync();
        }
        else if (!screenOffBusy && !exiting && !readOnlyDeviceRefresh && current != null &&
            screenOffPreference.Allows(current.DeviceId) && screenOffAttempted == null && HasWindow(current))
            await StartCardScreenOffAsync(current);
        if (screenWindows.Count==0 && screenOffKeeper==null && !screenOffBusy) screenOffTimer?.Stop();
        DrawScreenOff();
    }

    async void ToggleCardScreenOff()
    {
        if (screenOffBusy || readOnlyDeviceRefresh) return;
        var target = GetAuthenticatedCardTarget();
        if (target == null) return;
        screenOffPreference.Select(target.DeviceId);
        bool enable = !screenOffPreference.Allows(target.DeviceId);
        screenOffMessage = null;
        try { screenOffPreference.SetEnabled(target.DeviceId, enable); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { screenOffMessage = "\u672A\u80FD\u4FDD\u5B58\u606F\u5C4F\u8BBE\u7F6E\u3002"; }
        if (!enable && SameScreenDevice(screenOffOwner, target)) await StopCardScreenOffAsync();
        if (enable)
        {
            screenOffAttempted = null;
            if (screenOffKeeper == null && screenOffPreference.Allows(target.DeviceId) && HasWindow(target))
                await StartCardScreenOffAsync(target);
        }
        DrawScreenOff();
    }

    async Task StartCardScreenOffAsync(CardNotificationTarget target)
    {
        screenOffAttempted = target;
        screenOffBusy=true;
        screenOffMessage=null;
        DrawScreenOff();
        try
        {
            bool Authorized()=>IsLiveNavigationTarget(target)&&Dispatcher.Invoke(()=>!exiting&&HasWindow(target)&&
                SameScreenDevice(GetAuthenticatedDeviceTarget(null),target));
            var keeper=await Task.Run(()=>Wea.Fluent.ApplicationLaunch.StartScreenOff(target.Transport,Authorized));
            if(exiting){StopOwnedScreenHelper(keeper);return;}
            screenOffOwner=target;
            screenOffKeeper=keeper;
            screenOffMessage="\u606F\u5C4F\u6A21\u5F0F\u5DF2\u542F\u52A8\uFF1B\u53D6\u6D88\u6216\u5173\u6389\u8BE5\u624B\u673A\u6240\u6709 WEA \u7A97\u53E3\u65F6\u6062\u590D\u3002";
        }
        catch(Exception) { screenOffMessage="\u672A\u80FD\u542F\u52A8\u606F\u5C4F\uFF1B\u8BF7\u786E\u8BA4\u624B\u673A\u5DF2\u89E3\u9501\u4E14\u539F\u8FDE\u63A5\u4ECD\u6709\u6548\u3002"; }
        finally { screenOffBusy=false;DrawScreenOff(); }
    }

    async Task StopCardScreenOffAsync()
    {
        var keeper=screenOffKeeper;
        var target=screenOffOwner;
        if(keeper==null||screenOffBusy)return;
        screenOffBusy=true;screenOffKeeper=null;screenOffOwner=null;
        DrawScreenOff();
        try
        {
            bool restored=await Task.Run(()=>{
                if(!StopOwnedScreenHelper(keeper)||!IsConfirmedLaunchTarget(target))return false;
                AdbHostDiscovery.RestoreMainDisplayPower(target.Epoch);
                return true;
            });
            screenOffMessage=restored?null:"\u606F\u5C4F\u4FDD\u6D3B\u5DF2\u53D6\u6D88\uFF0C\u672A\u786E\u8BA4\u4EAE\u5C4F\uFF0C\u53EF\u7528\u624B\u673A\u7535\u6E90\u952E\u3002";
        }
        catch(Exception){screenOffMessage="\u606F\u5C4F\u4FDD\u6D3B\u5DF2\u53D6\u6D88\uFF0C\u672A\u786E\u8BA4\u4EAE\u5C4F\uFF0C\u53EF\u7528\u624B\u673A\u7535\u6E90\u952E\u3002";}
        finally{screenOffBusy=false;DrawScreenOff();}
    }

    static bool StopOwnedScreenHelper(Process keeper)
    {
        try { if (!keeper.HasExited) keeper.Kill(); return keeper.WaitForExit(1200); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
        finally { keeper.Dispose(); }
    }

    void DisposeScreenOff()
    {
        screenOffTimer?.Stop();
        foreach(var tracked in screenWindows)tracked.Child.Dispose();
        screenWindows.Clear();
        if(screenOffKeeper==null)return;
        var keeper=screenOffKeeper;
        screenOffKeeper=null;
        screenOffOwner=null;
        StopOwnedScreenHelper(keeper); // scrcpy cleanup remains in charge at application shutdown.
    }
}