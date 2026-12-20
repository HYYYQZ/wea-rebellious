using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Wea.Core;

namespace Wea.App;

public partial class MainWindow
{
    string rememberedCardFeedback;

    void LoadRememberedCard()
    {
#if !WEA_Z2R_TEST && !WEA_FIRST_SETUP_TEST
        if (appSource is not SharedAdbInventorySource) return;
        var hint = UsbResumeHint.Load(UsbResumeHint.PathForCurrentUser());
        if (hint?.ProfileId != rememberedCard?.ProfileId) rememberedCardFeedback = null;
        if (hint == null)
        {
            rememberedCard = null;
            rememberedCardName = null;
            return;
        }
        rememberedCard = hint;
        if (rememberedCardName == null || rememberedCardProfileNameId != hint.ProfileId)
        {
            rememberedCardProfileNameId = hint.ProfileId;
            rememberedCardName = "\u5DF2\u914D\u5BF9\u8BBE\u5907";
            try
            {
                var profile = GetPortMappingManager().GetDeviceProfiles().SingleOrDefault(p => p.DeviceId == hint.ProfileId);
                if (profile != null) rememberedCardName = profile.Name;
            }
            catch (Exception error) { System.Diagnostics.Debug.WriteLine("Device card label: "+error.GetType().Name); }
        }
#endif
    }

#if !WEA_Z2R_TEST && !WEA_FIRST_SETUP_TEST
    Guid rememberedCardProfileNameId;
    bool RememberedCardBusy => activeUsbRecovery != null || Volatile.Read(ref manualPreparation) != 0;
#else
    bool RememberedCardBusy => false;
#endif

    bool MatchesRememberedCard(AdbDevice selected, MqttPublicBusSession session)
    {
#if !WEA_Z2R_TEST && !WEA_FIRST_SETUP_TEST
        if (rememberedCard != null)
            return usbSessionStamp is { } stamp && stamp.ProfileId == rememberedCard.ProfileId &&
                stamp.ProfileId == session.DeviceId && stamp.Serial == selected.Transport &&
                stamp.Epoch == selected.TransportId && ReferenceEquals(stamp.Connection, session.Connection);
#endif
        return true;
    }

    async Task RetryRememberedCardAsync()
    {
#if !WEA_Z2R_TEST && !WEA_FIRST_SETUP_TEST
        if (rememberedCard == null || RememberedCardBusy || GetAuthenticatedCardTarget() != null) return;
        cardReconnect.IsEnabled = false;
        try
        {
            Guid profile = rememberedCard.ProfileId;
            long version = deviceConnectionSelection.Version;
            var network = await Task.Run(() =>
            {
                var inventory = AdbHostDiscovery.DiscoverRunningServer(1200);
                return inventory.Select(d => d == null ? null :
                    DeviceConnectionSelection.FindNetworkResumeCandidate(inventory, d.Transport, d.TransportId))
                    .Where(d => d != null).ToArray();
            });
            if (exiting || profile != rememberedCard?.ProfileId || version != deviceConnectionSelection.Version ||
                RememberedCardBusy || GetAuthenticatedCardTarget() != null) return;
            if (network.Length == 0) await RecoverRememberedUsbAsync(true);
            else if (network.Length != 1)
                rememberedCardFeedback = "检测到多条 TCP/IP 连接。请不要重配，只保留要恢复的一条再试。";
            else if (System.Windows.MessageBox.Show(this,
                "通过 " + network[0].Transport + " 继续校验原手机的配对？",
                "恢复 TCP/IP 连接", System.Windows.MessageBoxButton.OKCancel,
                System.Windows.MessageBoxImage.Question, System.Windows.MessageBoxResult.Cancel) == System.Windows.MessageBoxResult.OK &&
                !exiting && profile == rememberedCard?.ProfileId && version == deviceConnectionSelection.Version &&
                GetAuthenticatedCardTarget() == null)
                await RecoverRememberedUsbAsync(true, network[0]);
        }
        catch (Exception error)
        {
            rememberedCardFeedback = "无法检查当前 ADB 连接，原配对已保留。";
            System.Diagnostics.Debug.WriteLine("Retry existing device: " + error.GetType().Name);
        }
        finally { UpdateDeviceCard(); }
#else
        await Task.CompletedTask;
#endif
    }
}
