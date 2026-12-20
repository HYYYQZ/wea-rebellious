namespace Wea.Core;

/// <summary>
/// Shared defaults for the MQTT Reverse preset. The mapping rule remains the
/// source of any user-configured Windows-side port.
/// </summary>
public static class MqttPortDefaults
{
    public const int PairedDesktopAndroidPort = 21885;
    public static bool IsPresetAndroidPort(int port) => port == AndroidPort || port == PairedDesktopAndroidPort;
#if WEA_Z2R_TEST
    public const int WindowsPort = 21884;
    public const int AndroidPort = 21884;
#else
    public const int WindowsPort = 21883;
    public const int AndroidPort = 21883;
#endif
}
