using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Wea.App;

public partial class MainWindow
{
    readonly DeviceAudioProcess deviceAudioProcess = new();
    DispatcherTimer deviceAudioTimer;
    CardNotificationTarget deviceAudioOwner, audioAttempted;
    bool deviceAudioBusy, deviceAudioClosed;
    string deviceAudioMessage;

    bool AudioWindowAlive(ScreenWindow window)
    {
        try { return !window.Child.HasExited; }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception) { return false; }
    }

    bool HasDeviceAudioWindow(CardNotificationTarget target) =>
        target != null && screenWindows.Any(w => SameScreenDevice(target, w.Target) && AudioWindowAlive(w));

    bool DeviceAudioEnabled(CardNotificationTarget target)
    {
        if (target == null) return false;
        try { return pinStore.IsMirrorAudioEnabled(target.DeviceId); }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return false; }
    }

    bool AudioAllowed(CardNotificationTarget target) =>
        DeviceAudioRunPolicy.ShouldRun(!deviceAudioClosed && !exiting && !mqttShutdownPending &&
            SameScreenDevice(target, GetAuthenticatedDeviceTarget(null)),
            DeviceAudioEnabled(target), HasDeviceAudioWindow(target));

    void DrawDeviceAudio()
    {
        if (deviceCard == null) return;
        var target = GetAuthenticatedDeviceTarget(null);
        string feedback = deviceAudioBusy ? "\u97F3\u9891\u6B63\u5728\u5207\u6362\u3002" :
            SameScreenDevice(target, deviceAudioOwner) && deviceAudioProcess.HasProcess ? "\u72EC\u7ACB\u97F3\u9891\u8FDB\u7A0B\u5DF2\u542F\u52A8\u3002" :
            SameScreenDevice(target, audioAttempted) ? deviceAudioMessage ?? "\u97F3\u9891\u8FDB\u7A0B\u5DF2\u7ED3\u675F\uFF0C\u53EF\u5173\u5F00\u91CD\u8BD5\u3002" :
            DeviceAudioEnabled(target) ? "\u6253\u5F00\u7A97\u53E3\u540E\u542F\u52A8\u97F3\u9891\u3002" : null;
        deviceCard.SetDeviceAudioFeedback(feedback);
    }

    void KickDeviceAudio()
    {
        if (deviceAudioClosed) return;
        deviceAudioTimer ??= new DispatcherTimer(DispatcherPriority.Background) { Interval=TimeSpan.FromMilliseconds(500) };
        if (!deviceAudioTimer.IsEnabled)
        {
            deviceAudioTimer.Tick -= DeviceAudioTick;
            deviceAudioTimer.Tick += DeviceAudioTick;
            deviceAudioTimer.Start();
        }
        _ = ReconcileDeviceAudioAsync();
    }

    async void DeviceAudioTick(object sender, EventArgs e) => await ReconcileDeviceAudioAsync();

    async Task ReconcileDeviceAudioAsync()
    {
        if (deviceAudioBusy || deviceAudioClosed) return;
        var current=GetAuthenticatedDeviceTarget(null);
        bool desired=AudioAllowed(current);
        if (!desired || !SameScreenDevice(current, audioAttempted))
        {
            audioAttempted=null;
            deviceAudioMessage=null;
        }
        if (deviceAudioProcess.HasProcess && (!desired || !SameScreenDevice(current, deviceAudioOwner)))
        {
            deviceAudioBusy=true; DrawDeviceAudio();
            try { if (await Task.Run(deviceAudioProcess.Stop)) deviceAudioOwner=null; }
            finally { deviceAudioBusy=false; DrawDeviceAudio(); }
            return; // confirmed old process exit before starting any replacement
        }
        if (!deviceAudioProcess.HasProcess)
        {
            deviceAudioOwner=null;
            if (desired && !readOnlyDeviceRefresh && audioAttempted==null && HasWindow(current))
            {
                audioAttempted=current;
                deviceAudioBusy=true; DrawDeviceAudio();
                try
                {
                    bool Authorized()=>!Dispatcher.HasShutdownStarted && IsLiveNavigationTarget(current) &&
                        Dispatcher.Invoke(()=>!readOnlyDeviceRefresh && AudioAllowed(current));
                    bool started=await Task.Run(()=>deviceAudioProcess.Install(Wea.Fluent.ApplicationLaunch.StartDeviceAudio(current.Transport,Authorized)));
                    if (started) deviceAudioOwner=current;
                    else deviceAudioMessage="\u97F3\u9891\u542F\u52A8\u5931\u8D25\uFF0C\u53EF\u5173\u5F00\u91CD\u8BD5\u3002";
                }
                catch (Exception) { deviceAudioMessage="\u97F3\u9891\u542F\u52A8\u5931\u8D25\uFF0C\u53EF\u5173\u5F00\u91CD\u8BD5\u3002"; }
                finally { deviceAudioBusy=false; DrawDeviceAudio(); }
            }
        }
        if (!screenWindows.Any(AudioWindowAlive) && !deviceAudioProcess.HasProcess && !deviceAudioBusy)
            deviceAudioTimer?.Stop();
        DrawDeviceAudio();
    }

    void DisposeDeviceAudio()
    {
        deviceAudioClosed=true;
        deviceAudioTimer?.Stop();
        deviceAudioProcess.Close();
    }
}
