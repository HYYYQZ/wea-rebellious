using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Wea.Core;

namespace Wea.App;

public partial class MainWindow
{
    readonly PairedDeviceNotes pairedDeviceNotes = new();
    bool choosingPairedProfile;
    bool clearingLocalPairings;

    void AddPairedDeviceSettings()
    {
        var panel = new StackPanel { Margin = new Thickness(0, 3, 0, 0) };
        panel.Children.Add(Text("已配对设备", 19, fg));
        panel.Children.Add(new TextBlock
        {
            Text = "这里显示此电脑保存的设备登记和配对状态，不代表设备当前在线。右键打开操作菜单；备注仅保存在本机。",
            Foreground = muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 10)
        });
        var rows = new StackPanel();
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        panel.Children.Add(rows);
        panel.Children.Add(message);
        var clear = Btn("清空本机设备");
        clear.HorizontalAlignment = HorizontalAlignment.Left;
        clear.Click += (_, _) => ClearLocalPairings(SetMessage, Reload);
        panel.Children.Add(clear);
        var menuTip = Text("清空本机登记、备注、配对和对应的本机端口规则。不改手机端、其他电脑或 ADB 授权。", 12, muted);
        menuTip.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(menuTip);
        content.Children.Add(Card(panel));

        void SetMessage(string text, bool success = false)
        {
            message.Text = text;
            message.Foreground = success ? green : orange;
        }

        void Reload()
        {
            rows.Children.Clear();
            clear.IsEnabled = false;
            try
            {
                var profiles = GetPortMappingManager().GetDeviceProfiles()
                    .OrderBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(profile => profile.DeviceId)
                    .ToArray();
#if !WEA_Z2R_TEST && !WEA_FIRST_SETUP_TEST
                clear.IsEnabled = profiles.Length > 0 && !clearingLocalPairings;
#endif
                foreach (var profile in profiles)
                {
                    bool? paired = ReadLocalPairingPresence(profile.DeviceId);
                    string note;
                    try { note = pairedDeviceNotes.Load(profile.DeviceId); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
                    { note = "备注读取失败"; }
                    var row = new DockPanel { Background = B("#302D2A"), Margin = new Thickness(0, 0, 0, 5),
                        LastChildFill = true };
                    var actions = Btn("⋯");
                    actions.ToolTip = "设备操作";
                    actions.Margin = new Thickness(4);
                    DockPanel.SetDock(actions, Dock.Right);
                    row.Children.Add(actions);
                    var labels = new StackPanel { Margin = new Thickness(9, 7, 5, 7) };
                    labels.Children.Add(Text(profile.Name, 14, fg));
                    var summary = Text((String.IsNullOrEmpty(note) ? "未添加备注" : note) +
                        "  ·  " + profile.DeviceId.ToString("N").Substring(0, 8), 12, muted);
                    summary.TextWrapping = TextWrapping.Wrap;
                    labels.Children.Add(summary);
                    labels.Children.Add(Text(paired switch
                    {
                        true => "本机已配对",
                        false => "已登记，待重新配对",
                        _ => "凭据状态未核实"
                    }, 12, paired == true ? green : muted));
                    row.Children.Add(labels);
                    var menu = new ContextMenu();
                    var use = new MenuItem { Header = "使用此设备", IsEnabled = paired == true };
                    use.Click += async (_, _) =>
                    {
                        if (choosingPairedProfile || clearingLocalPairings) return;
                        await ChooseRegisteredDeviceAsync(profile, SetMessage);
                    };
                    var edit = new MenuItem { Header = "编辑本机备注" };
                    edit.Click += (_, _) =>
                    {
                        if (EditPairedDeviceNote(profile, SetMessage)) Reload();
                    };
                    menu.Items.Add(use); menu.Items.Add(edit);
#if !WEA_Z2R_TEST && !WEA_FIRST_SETUP_TEST
                    var remove = new MenuItem { Header = "删除此设备" };
                    remove.Click += (_, _) => ClearLocalPairings(SetMessage, Reload, profile.DeviceId);
                    menu.Items.Add(remove);
#endif
                    row.ContextMenu = menu;
                    actions.Click += (_, _) =>
                    {
                        menu.PlacementTarget = actions; menu.Placement = PlacementMode.Bottom; menu.IsOpen = true;
                    };
                    rows.Children.Add(row);
                }
                if (rows.Children.Count == 0) rows.Children.Add(Text("此电脑还没有保存的设备登记。", 13, muted));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                rows.Children.Add(Text("无法读取本机设备登记；没有修改配对。", 13, orange));
            }
        }
        Reload();
    }

    static bool? ReadLocalPairingPresence(Guid deviceId)
    {
        try { return ProtectedMqttBusCredentialStore.HasDeviceCredential(deviceId); }
        catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException or
            UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Security.SecurityException)
        { return null; }
    }

    void ClearLocalPairings(Action<string, bool> report, Action reload, Guid? selected = null)
    {
#if WEA_Z2R_TEST || WEA_FIRST_SETUP_TEST
        report("隔离测试版不清除本机配对。", false);
#else
        if (clearingLocalPairings || !CanClearLocalPairings())
        {
            report("请先退出其他牛马 EXE，并停止当前配对或通知/MQTT 会话后重试。", false);
            return;
        }
        clearingLocalPairings = true;
        try
        {
            var manager = GetPortMappingManager();
            Guid[] ReadIds() => manager.GetDeviceProfiles().Where(profile => !selected.HasValue || profile.DeviceId == selected.Value)
                .Select(profile => profile.DeviceId).OrderBy(id => id).ToArray();
            var ids = ReadIds();
            if (ids.Length is 0 or > 128) { report("没有可清除的本机设备。", false); return; }
            var targets = ids.ToHashSet();
            bool HasLiveOwnedRules() {
                var current = manager.GetBoundDevices().Select(binding => binding.DeviceId).ToHashSet();
                return manager.GetRules().Any(rule => targets.Contains(rule.DeviceId) && current.Contains(rule.DeviceId) && rule.IsOwnedByWea);
            }
            var title = selected.HasValue ? "删除此设备" : "清空本机设备";
            var scope = selected.HasValue ? "只删除所选设备（" + selected.Value.ToString("N").Substring(0, 8) + "）" : "删除全部 " + ids.Length + " 条本机设备记录";
            if (MessageBox.Show(this, scope + "的登记、备注、配对和本机端口规则。手机端、其他电脑和 ADB 授权不变。再次使用这些设备需要重新配对。",
                title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            if (!CanClearLocalPairings() || !ids.SequenceEqual(ReadIds()) || HasLiveOwnedRules())
            { report("会话或本机列表已变化，或仍有运行中的端口映射。请停止对应映射后再试。", false); return; }

            var result = WindowsPairingReset.Clear(ids, CanClearLocalPairings);
            if (result.Blocked || result.FailedCredentials > 0 || result.HintFailed)
            { report("未能清完本机配对。登记仍保留，可重试剩余项目。", false); return; }
            foreach (var id in ids) pairedDeviceNotes.Save(id, "");
            if (!manager.ForgetLocalDeviceProfiles(targets))
            { report("配对已清除，但登记或端口状态变了。请重试。", false); return; }
            if (wirelessResume is { } wireless && targets.Contains(wireless.Id)) ForgetWireless();
            LoadRememberedCard();
            UpdateDeviceCard();
            report(selected.HasValue ? "已删除所选设备的本机记录。" : $"已清空 {ids.Length} 条本机设备记录。", true);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException or
            UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Security.SecurityException)
        { report("没有完全清除。列表已刷新，请检查剩余记录后重试。", false); }
        finally
        {
            clearingLocalPairings = false;
            reload();
        }
#endif
    }

#if !WEA_Z2R_TEST && !WEA_FIRST_SETUP_TEST
    bool CanClearLocalPairings()
    {
        if (exiting || mqttShutdownPending || choosingPairedProfile || VolatilePreparationBusy() ||
            activeUsbRecovery != null || preparationShutdown.IsCancellationRequested ||
            mqttBusPage?.HasActiveResources == true || mqttPublicBus?.HasActiveResources == true ||
            mqttNotificationPage?.HasActiveResources == true || mqttControlPage?.HasPendingDeviceOperation == true) return false;
        // A second packaged WEA.exe in this Windows session could have its own
        // broker or pairing state; do not clear underneath that instance.
        System.Diagnostics.Process[] otherInstances = null;
        try
        {
            using var current = System.Diagnostics.Process.GetCurrentProcess();
            otherInstances = System.Diagnostics.Process.GetProcessesByName(current.ProcessName);
            return !otherInstances.Any(instance => instance.Id != current.Id && instance.SessionId == current.SessionId);
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
            or UnauthorizedAccessException or System.Security.SecurityException)
        { return false; }
        finally { if (otherInstances != null) foreach (var instance in otherInstances) instance.Dispose(); }
    }
#endif

    bool EditPairedDeviceNote(PortMappingDeviceProfile profile, Action<string, bool> report)
    {
        try
        {
            var dialog = new Window { Owner = this, Title = "编辑本机设备备注",
                Width = 480, Height = 220, ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = bg, Foreground = fg };
            var form = new StackPanel { Margin = new Thickness(18) };
            form.Children.Add(Text(profile.Name, 16, fg));
            form.Children.Add(Text("留空可删除备注。不要填写密码或配对凭据。", 12, muted));
            var value = new TextBox { Text = pairedDeviceNotes.Load(profile.DeviceId), MaxLength = PairedDeviceNotes.MaxLength,
                Padding = new Thickness(8), Margin = new Thickness(0, 9, 0, 7) };
            System.Windows.Automation.AutomationProperties.SetName(value, "设备备注");
            form.Children.Add(value);
            var save = Btn("保存备注"); save.IsDefault = true;
            var cancel = Btn("取消"); cancel.IsCancel = true;
            save.Click += (_, _) => dialog.DialogResult = true;
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(save); buttons.Children.Add(cancel); form.Children.Add(buttons);
            dialog.Content = form;
            dialog.Loaded += (_, _) => { value.Focus(); value.SelectAll(); };
            if (dialog.ShowDialog() != true) return false;
            if (!GetPortMappingManager().GetDeviceProfiles().Any(item => item.DeviceId == profile.DeviceId))
                throw new InvalidOperationException("Device profile no longer exists.");
            pairedDeviceNotes.Save(profile.DeviceId, value.Text);
            report("本机备注已保存。", true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Text.Json.JsonException)
        {
            report("没能保存备注；配对信息没有改变。", false);
            return false;
        }
    }

    async Task ChooseRegisteredDeviceAsync(PortMappingDeviceProfile profile, Action<string, bool> report)
    {
#if WEA_Z2R_TEST || WEA_FIRST_SETUP_TEST
        await Task.CompletedTask;
        report("隔离测试版不从系统设置启动已有配对。", false);
#else
        if (choosingPairedProfile || clearingLocalPairings || exiting || VolatilePreparationBusy())
        { report("请等当前设备准备完成。", false); return; }
        if (ReadLocalPairingPresence(profile.DeviceId) != true)
        { report("此设备没有可用的本机配对凭据。请先在设备连接页重新配对。", false); return; }
        choosingPairedProfile = true;
        int page = generation;
        long version = deviceConnectionSelection.Version;
        try
        {
            if (mqttPublicBus?.HasActiveResources == true && mqttPublicBus.DeviceId != profile.DeviceId)
            { report("另一设备的 MQTT 会话仍在使用；先停止该会话再切换。", false); return; }
            report("正在查找此登记对应的设备…", true);
            var manager = GetPortMappingManager();
            var resolution = await Task.Run(() =>
            {
                var inventory = AdbHostDiscovery.DiscoverRunningServer(2500);
                if (!manager.GetDeviceProfiles().Any(item => item.DeviceId == profile.DeviceId))
                    return (Inventory: inventory, Candidate: (AdbDevice)null);
                if (manager.TryResolveCurrentTransport(profile.DeviceId, inventory, out string transport))
                {
                    return (Inventory: inventory, Candidate: PairedDeviceLookup.Resolve(inventory, transport, null));
                }
                var hint = UsbResumeHint.Load(UsbResumeHint.PathForCurrentUser());
                if (hint?.ProfileId != profile.DeviceId) return (Inventory: inventory, Candidate: (AdbDevice)null);
                var candidate = hint.FindCandidate(inventory, AdbHostDiscovery.ReadUniqueUsbTransportId(1200));
                return (Inventory: inventory, Candidate: PairedDeviceLookup.Resolve(inventory, null, candidate));
            });
            if (exiting || generation != page) return;
            if (version != deviceConnectionSelection.Version || VolatilePreparationBusy())
            { report("设备选择已变更，请重试。", false); return; }
            if (resolution.Candidate is not { } target || String.IsNullOrWhiteSpace(target.TransportId))
            {
                report("未找到与此登记可靠匹配的在线设备。请连接原手机，或到设备连接页手动确认；不会把其他手机自动绑定到此登记。", false);
                return;
            }
            if (mqttPublicBus?.HasActiveResources == true && mqttPublicBus.DeviceId != profile.DeviceId)
            { report("另一设备的 MQTT 会话仍在使用；先停止该会话再切换。", false); return; }
            deviceConnectionSelection.Update(resolution.Inventory);
            if (!deviceConnectionSelection.Select(target.Transport, target.TransportId))
            { report("设备连接已变化，请重试。", false); return; }
            RefreshSharedDeviceChooser();
            var result = await InitializeRegisteredDeviceAsync(new DevicePreparationTarget(target.Transport,
                target.TransportId, profile.Name), profile.DeviceId);
            if (generation != page || exiting) return;
            if (result == DevicePreparationOutcome.ManualStatusReceived)
            {
                ShowPage("设备连接", true);
                return;
            }
            report("还未收到该设备的已配对认证状态。现有配对未被替换。", false);
        }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException
            or ArgumentException or System.Net.Sockets.SocketException)
        { if (generation == page && !exiting) report("没能核验设备连接；未发起新配对。", false); }
        finally { choosingPairedProfile = false; }
#endif
    }

#if !WEA_Z2R_TEST && !WEA_FIRST_SETUP_TEST
    bool VolatilePreparationBusy() => pairingSetupPage?.IsBusy == true || DesktopPairingExchange.IsBusy ||
        System.Threading.Volatile.Read(ref manualPreparation) != 0;
#endif
}
