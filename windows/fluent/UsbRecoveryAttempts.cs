namespace Wea.App;

internal sealed class UsbRecoveryAttempts
{
    private string epoch;
    private int attempts;
    private long lastAttemptMilliseconds;

    internal bool TryBegin(string transportId, long nowMilliseconds)
    {
        if (string.IsNullOrEmpty(transportId)) return false;
        if (!string.Equals(epoch, transportId, System.StringComparison.Ordinal))
        {
            epoch = transportId;
            attempts = 0;
        }
        if (attempts >= 3 || (attempts > 0 && nowMilliseconds - lastAttemptMilliseconds < 20000))
            return false;
        attempts++;
        lastAttemptMilliseconds = nowMilliseconds;
        return true;
    }

    internal static bool HasCurrentTransport(System.Collections.Generic.IList<Wea.Core.AdbDevice> inventory,string serial,string epoch)
    {
        if (inventory == null) return true; // Unknown is not evidence of disconnect.
        foreach (var device in inventory)
            if (device != null && device.State == "device" && device.Transport == serial && device.TransportId == epoch)
                return true;
        return false;
    }

    internal void DeviceAbsent() { epoch = null; attempts = 0; }
}
