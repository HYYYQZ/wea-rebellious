using System;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Wea.App;

public partial class MainWindow
{
    CardNotificationTarget telemetryTarget;
    DeviceTelemetrySnapshot recentTelemetry;
    long nextDeviceTelemetry, recentTelemetryAt, navigationTelemetryDemandUntil;
    bool deviceTelemetryInFlight;
    DispatcherTimer deviceTelemetryTimer;

    // One sampler per MainWindow/session. The card and live navigation rails
    // only read its cache; they never submit their own ADB requests.
    void EnsureDeviceTelemetryTimer()
    {
        if (deviceTelemetryTimer != null || exiting) return;
        deviceTelemetryTimer = new DispatcherTimer(DispatcherPriority.Background)
        { Interval = TimeSpan.FromSeconds(5) };
        deviceTelemetryTimer.Tick += (_, _) => SampleDeviceTelemetry();
        Closed += (_, _) => deviceTelemetryTimer.Stop();
        deviceTelemetryTimer.Start();
    }

    void UpdateCardTelemetry()
    {
        if (deviceCard == null || exiting) return;
        EnsureDeviceTelemetryTimer();
        RefreshTelemetryTarget();
        deviceCard.UpdateTelemetry(GetFreshTelemetry());
        SampleDeviceTelemetry();
    }

    internal DeviceTelemetrySnapshot ReadNavigationTelemetry(string transport, string epoch)
    {
        if (!Dispatcher.CheckAccess() || exiting) return null;
        var current = RefreshTelemetryTarget();
        if (current == null || !StringComparer.Ordinal.Equals(transport, current.Transport) ||
            !StringComparer.Ordinal.Equals(epoch, current.Epoch)) return null;
        navigationTelemetryDemandUntil = Environment.TickCount64 + 10_000;
        EnsureDeviceTelemetryTimer();
        return GetFreshTelemetry();
    }

    CardNotificationTarget RefreshTelemetryTarget()
    {
        var current = !readOnlyDeviceRefresh && !exiting ? GetAuthenticatedDeviceTarget(null) : null;
        if (current != telemetryTarget)
        {
            telemetryTarget = current;
            recentTelemetry = null;
            recentTelemetryAt = 0;
            nextDeviceTelemetry = 0;
            navigationTelemetryDemandUntil = 0;
            deviceCard?.UpdateTelemetry(null);
        }
        return current;
    }

    DeviceTelemetrySnapshot GetFreshTelemetry() =>
        recentTelemetry != null && Environment.TickCount64 - recentTelemetryAt < 45_000 ? recentTelemetry : null;

    async void SampleDeviceTelemetry()
    {
        var current = RefreshTelemetryTarget();
        long now = Environment.TickCount64;
        bool cardVisible = deviceCard?.IsVisible == true && IsVisible && WindowState != System.Windows.WindowState.Minimized;
        if (current == null || (!cardVisible && now >= navigationTelemetryDemandUntil) ||
            deviceTelemetryInFlight || now < nextDeviceTelemetry) return;
        deviceTelemetryInFlight = true;
        nextDeviceTelemetry = now + 30_000;
        DeviceTelemetrySnapshot sample = null;
        try
        {
            sample = await Task.Run(() =>
            {
                if (!IsConfirmedLaunchTarget(current)) return null;
                var read = DeviceTelemetry.Read(current.Epoch);
                return IsConfirmedLaunchTarget(current) ? read : null;
            });
        }
        catch (Exception) { /* Unavailable or disconnected readings remain unknown. */ }
        finally
        {
            deviceTelemetryInFlight = false;
            if (!exiting && current == RefreshTelemetryTarget())
            {
                recentTelemetry = sample;
                recentTelemetryAt = Environment.TickCount64;
                deviceCard?.UpdateTelemetry(sample);
            }
        }
    }
}
