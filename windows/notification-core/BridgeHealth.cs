namespace Wea.Notification;

// Host observers provide each fact; this does not install/start a service,
// connect a device, authenticate a peer or display a notification.
public enum BridgeHealth { Disabled, NotInstalled, ServiceStopped, Faulted, WaitingForDevice, Authenticating, WaitingForDesktop, Ready }
public sealed record BridgeFacts(bool RequestedEnabled, bool ServiceInstalled, bool ServiceRunning, bool Faulted, bool DeviceAvailable, bool PeerAuthenticated, bool DesktopSinkReady);
public static class BridgeHealthEvaluator
{
    public static BridgeHealth Evaluate(BridgeFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.RequestedEnabled) return BridgeHealth.Disabled;
        if (!facts.ServiceInstalled) return BridgeHealth.NotInstalled;
        if (!facts.ServiceRunning) return BridgeHealth.ServiceStopped;
        if (facts.Faulted) return BridgeHealth.Faulted;
        if (!facts.DeviceAvailable) return BridgeHealth.WaitingForDevice;
        if (!facts.PeerAuthenticated) return BridgeHealth.Authenticating;
        if (!facts.DesktopSinkReady) return BridgeHealth.WaitingForDesktop;
        return BridgeHealth.Ready;
    }
}
