#if WEA_FIRST_SETUP_TEST
using System;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Wea.Core;

namespace Wea.App;

internal static class DesktopOrdinaryPairingValidation
{
    internal static bool Enabled => Environment.GetEnvironmentVariable("WEA_ORDINARY_PAIRING_VALIDATION") == "1";
    private static readonly Guid FixtureId = Guid.Parse("9ee66527-207d-4e16-95d1-31a53207f52d");

    internal static bool RequestClose() => DesktopPairingExchange.RequestClose();

    internal static async Task<DevicePreparationOutcome> Run(DevicePreparationTarget target,
        Func<AdbDevice> selected, Action<string> report)
    {
        if (!Enabled) return DevicePreparationOutcome.NotReady;
        var result = await DesktopPairingExchange.Run(target, selected, FixtureId,
            () => MqttPairingPayload.SerializeUtf8(60123, FixtureId, "fixture", "synthetic-only"),
            validation: true, verifyFixture: () =>
            {
                var hash = Environment.GetEnvironmentVariable("WEA_ORDINARY_PAIRING_APK_SHA256") ?? "";
                return Regex.IsMatch(hash, @"\A[0-9a-fA-F]{64}\z") &&
                    StringComparer.OrdinalIgnoreCase.Equals(hash, AdbHostDiscovery.PairingTestApkHash(target.TransportId, true));
            }, report: report);
        return result switch
        {
            FirstPairingDelivery.Result.Saved => DevicePreparationOutcome.TestConfigSaved,
            FirstPairingDelivery.Result.ReceiptUnknown => DevicePreparationOutcome.PairingReceiptUnknown,
            _ => DevicePreparationOutcome.NotReady
        };
    }
}
#endif
