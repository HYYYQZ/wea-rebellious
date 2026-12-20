using System;
using System.Linq;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Wea.Core;

namespace Wea.App;

internal interface IMqttNotificationControl
{
    IReadOnlyList<(Guid DeviceId, string Name, string Transport)> GetUserDevices();
    Task<MqttNotificationControlProtocol.Status> RefreshForUserAsync(Guid deviceId);
    Task<(Guid DeviceId, string Transport)?> GetActiveBoundDeviceAsync() => Task.FromResult<(Guid, string)?>(null);
    Task<MqttNotificationControlProtocol.Status> ReadExistingStatusAsync(Guid deviceId, string transport) => Task.FromResult<MqttNotificationControlProtocol.Status>(null);
    Task<MqttNotificationControlProtocol.Status> ToggleForUserAsync(Guid deviceId);
    bool IsWindowsNotificationSubscribed { get; }
    string WindowsBusState { get; }
    string BusinessState { get; }
    string ActivationState { get; }
    string ToastState { get; }
    string MappingState(Guid deviceId);



    Task<string> PreparePairingAsync(Guid deviceId);
    void RequirePairedDevice(Guid deviceId);
    Task<List<AdbDevice>> DiscoverDevicesAsync();
    Task ConfirmDeviceAsync(Guid deviceId, string transport, string transportId);
}

/// <summary>Low-configuration, authenticated enable/disable surface for a #15-bound device.</summary>
internal sealed class MqttNotificationControlPage : UserControl
{
    private readonly IMqttNotificationControl controller;
    private readonly PortMappingManager portMappings;
    private readonly Brush foreground;
    private readonly Brush muted;
    private readonly Brush warning;
    private readonly ComboBox devices = new();
    private readonly NotificationChannelFilterPanel channelFilterPanel;
    private readonly Button refreshButton;
    private readonly Button confirmBindingButton;
    private readonly Button toggleButton;

    private readonly Button firstSetupButton;
    private readonly TextBlock identityState;
    private readonly TextBlock busState;
    private readonly TextBlock phoneConnectionState;
    private readonly TextBlock phonePermissionState;
    private readonly TextBlock phoneSubscriptionState;
    private readonly TextBlock windowsSubscriptionState;
    private readonly TextBlock toastState;
    private readonly TextBlock businessState;
    private readonly TextBlock activationState;
    private readonly TextBlock messageState;
    private readonly TextBlock operationState;
    private readonly MqttNotificationControlFeedback feedback = new();
    private readonly DispatcherTimer refreshTimer;
    private bool populating;
    internal bool HasPendingDeviceOperation => busy;
    private bool busy;
    private Guid operationDeviceId;

    private Guid? explicitDeviceId;
    private bool loadingDevices;
    private Guid observedDeviceId;
    private sealed class Choice
    {
        public Guid DeviceId { get; init; }
        public string Name { get; init; }
        public string Transport { get; init; }
        public override string ToString() => Name + (String.IsNullOrWhiteSpace(Transport) ? " · 需要确认本次连接" : " · " + Transport);
    }

    private sealed class CurrentDeviceChoice
    {
        public AdbDevice Device { get; init; }
        public string Transport => Device?.Transport;
        public string TransportId => Device?.TransportId;
        public override string ToString()
        {
            string model = String.IsNullOrWhiteSpace(Device.Model) ? "Android 设备" : Device.Model.Replace('_', ' ');
            return model + " · " + Device.Transport + " · 当前 transport_id " + Device.TransportId;
        }
    }

    internal MqttNotificationControlPage(IMqttNotificationControl sharedController, PortMappingManager mappings,
        Brush foreground, Brush muted, Brush warning, Action openFirstSetup = null)
    {
        controller = sharedController ?? throw new ArgumentNullException(nameof(sharedController));
        portMappings = mappings ?? throw new ArgumentNullException(nameof(mappings));
        this.foreground = foreground;
        this.muted = muted;
        this.warning = warning;

        var root = new StackPanel();
        root.Children.Add(Text("选择已登记设备，然后启用或停用。WEA 自动复用 #15 设备身份、MQTT 端口和认证配置。首次配对或 Android 系统通知访问授权仍需单独完成。", 14, muted));

        var selection = new StackPanel();
        firstSetupButton = Button("首次设置");
        AutomationProperties.SetAutomationId(firstSetupButton, "notificationBridgeFirstSetup");
        firstSetupButton.Click += (_, _) => openFirstSetup?.Invoke();
        firstSetupButton.IsEnabled = openFirstSetup is not null;
        selection.Children.Add(firstSetupButton);
        selection.Children.Add(Text("已登记设备", 17, foreground));
        var actions = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        refreshButton = Button("刷新设备");
        refreshButton.Click += async (_, _) => await LoadDevicesAsync();
        DockPanel.SetDock(refreshButton, Dock.Right);
        actions.Children.Add(refreshButton);
        devices.Padding = new Thickness(8);
        devices.SelectionChanged += async (_, _) =>
        {
            channelFilterPanel?.SelectDevice((devices.SelectedItem as Choice)?.DeviceId ?? Guid.Empty);
            if (!populating && devices.SelectedItem is Choice selected)
            {
                explicitDeviceId = selected.DeviceId;
                if (operationDeviceId != selected.DeviceId)
                {
                    operationDeviceId = selected.DeviceId;
                    feedback.ResetForDevice();
                    SetLastOperation(feedback.LastOperation, muted);
                }
                await RefreshSelectedAsync(selected);
            }
        };
        AutomationProperties.SetName(devices, "选择已登记通知设备");
        AutomationProperties.SetAutomationId(devices, "notificationBridgeDevicePicker");
        actions.Children.Add(devices);
        selection.Children.Add(actions);
        confirmBindingButton = Button("确认当前已配对设备");
        confirmBindingButton.HorizontalAlignment = HorizontalAlignment.Left;
        confirmBindingButton.Click += async (_, _) => await ConfirmCurrentDeviceAsync();
        AutomationProperties.SetName(confirmBindingButton, "为所选已登记身份确认当前 Android 连接");
        AutomationProperties.SetAutomationId(confirmBindingButton, "notificationBridgeConfirmCurrentDevice");
        selection.Children.Add(confirmBindingButton);
        toggleButton = Button("检查设备状态");
        toggleButton.FontSize = 16;
        toggleButton.HorizontalAlignment = HorizontalAlignment.Left;
        toggleButton.Margin = new Thickness(0, 12, 0, 0);
        toggleButton.Click += async (_, _) => await ToggleAsync();
        AutomationProperties.SetName(toggleButton, "启用或停用所选设备通知桥");
        AutomationProperties.SetAutomationId(toggleButton, "notificationBridgeToggle");
        selection.Children.Add(toggleButton);
        messageState = Text(feedback.CurrentStatus, 13, muted);
        messageState.Margin = new Thickness(0, 8, 0, 0);
        selection.Children.Add(messageState);
        operationState = Text(feedback.LastOperation, 13, muted);
        operationState.Margin = new Thickness(0, 5, 0, 0);
        selection.Children.Add(operationState);
        root.Children.Add(Card(selection));

        var status = new StackPanel();
        status.Children.Add(Text("就绪状态", 18, foreground));
        identityState = AddStatus(status, "设备身份 / 映射：等待选择设备");
        busState = AddStatus(status, "WEA 认证总线：未连接");
        phoneConnectionState = AddStatus(status, "手机 MQTT：尚未检查");
        phonePermissionState = AddStatus(status, "手机通知访问 / 监听：尚未检查");
        phoneSubscriptionState = AddStatus(status, "手机通知转发 / Topic 订阅：尚未检查");
        windowsSubscriptionState = AddStatus(status, "Windows Toast 及通知订阅：尚未检查");
        toastState = AddStatus(status, "Windows Toast 身份：尚未检查");
        businessState = AddStatus(status, "业务执行：等待通知");
        activationState = AddStatus(status, "Toast 点击：尚未发生");
        root.Children.Add(Card(status));
        if (sharedController is MqttNotificationBridgePage bridge)
        {
            channelFilterPanel = new NotificationChannelFilterPanel(bridge.ChannelFilter, foreground, muted);
            channelFilterPanel.SelectDevice(Guid.Empty);
            root.Children.Add(Card(channelFilterPanel));
        }
        root.Children.Add(Card(Text("手机首次通知访问仍由用户在 Android 系统设置中授权。WEA 不会读取通知正文来判断连接状态，也不会替用户更改系统授权。", 13, muted)));
        Content = root;

        refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        refreshTimer.Tick += async (_, _) =>
        {
            if (!IsVisible || busy || loadingDevices) return;
            if (explicitDeviceId.HasValue && devices.SelectedItem is Choice selected) await RefreshSelectedAsync(selected);
            else await LoadDevicesAsync();
        };
        refreshTimer.Start();
        SetEnabled(false);
        Loaded += (_, _) => _ = LoadDevicesAsync();
    }

    internal void Dispose() => refreshTimer.Stop();

    private void SetCurrentStatus(string message, Brush color)
    {
        feedback.SetCurrentStatus(message);
        messageState.Text = feedback.CurrentStatus;
        messageState.Foreground = color;
    }

    private void SetLastOperation(string message, Brush color)
    {
        feedback.SetLastOperation(message);
        operationState.Text = feedback.LastOperation;
        operationState.Foreground = color;
    }

    private async Task ConfirmCurrentDeviceAsync()
    {
        if (busy || devices.SelectedItem is not Choice selected) return;
        busy = true;
        SetEnabled(false);
        operationDeviceId = selected.DeviceId;
        SetLastOperation("最近操作：正在确认当前 ADB 连接…", muted);
        bool confirmed = false;
        try
        {
            controller.RequirePairedDevice(selected.DeviceId);

            var discovered = await controller.DiscoverDevicesAsync();
            var online = discovered.Where(device => device is not null && device.State == "device" &&
                    !String.IsNullOrWhiteSpace(device.Transport) && !String.IsNullOrWhiteSpace(device.TransportId))
                .ToArray();
            if (online.Length == 0)
                throw new InvalidOperationException("当前 ADB Host 没有可确认的在线设备；没有启动或重启 ADB 服务。");

            var existingBindings = portMappings.GetBoundDevices();
            var safeCandidates = online.Where(candidate => !existingBindings.Any(binding =>
                binding.DeviceId != selected.DeviceId && StringComparer.Ordinal.Equals(binding.Transport, candidate.Transport))).ToArray();
            if (safeCandidates.Length == 0)
                throw new InvalidOperationException("当前在线连接已绑定到其他 WEA 身份；为保护其映射，本次确认被拒绝。");

            var candidate = ChooseCurrentDevice(selected, safeCandidates);
            if (candidate is null)
            {
                SetLastOperation("最近操作：已取消设备确认；绑定和映射未改动。", muted);
                return;
            }

            var current = await controller.DiscoverDevicesAsync();
            var exact = current.Where(device => device is not null && device.State == "device" &&
                    StringComparer.Ordinal.Equals(device.Transport, candidate.Transport) &&
                    StringComparer.Ordinal.Equals(device.TransportId, candidate.TransportId))
                .ToArray();
            if (exact.Length != 1)
                throw new InvalidOperationException("所选 ADB 连接在确认前已断开或 transport_id 已变化；请刷新并重新确认。");
            if (portMappings.GetBoundDevices().Any(binding => binding.DeviceId != selected.DeviceId &&
                    StringComparer.Ordinal.Equals(binding.Transport, candidate.Transport)))
                throw new InvalidOperationException("所选连接已被绑定到其他 WEA 身份；没有更改任何映射。");

            await controller.ConfirmDeviceAsync(selected.DeviceId, candidate.Transport, candidate.TransportId);
            SetLastOperation("最近操作：已将当前连接显式绑定到“" + selected.Name + "”；本次 transport_id 未持久化。", foreground);
            confirmed = true;
        }
        catch (Exception error)
        {
            SetLastOperation("最近操作：设备确认失败；" + FormatFailure(error), warning);
        }
        finally
        {
            busy = false;
            SetEnabled(true);
        }

        if (confirmed)
        {
            await LoadDevicesAsync(refreshSelection: false);
            if (devices.SelectedItem is Choice rebound)
            {
                identityState.Text = "设备身份 / 映射：" + controller.MappingState(rebound.DeviceId);
                SetCurrentStatus("本次连接已确认；按启用时会核验 MQTT 与手机状态。", foreground);
            }
        }
    }

    private CurrentDeviceChoice ChooseCurrentDevice(Choice profile, AdbDevice[] candidates)
    {
        var dialog = new Window
        {
            Title = "确认当前 Android 连接",
            Owner = Window.GetWindow(this),
            Width = 620,
            Height = 320,
            MinWidth = 560,
            MinHeight = 280,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)new BrushConverter().ConvertFromString("#171717"),
            Foreground = foreground,
            FontFamily = new FontFamily("Microsoft YaHei UI")
        };
        var root = new StackPanel { Margin = new Thickness(22) };
        root.Children.Add(Text("请确认当前连接确实是已配对身份“" + profile.Name + "”。旧 transport_id 不会恢复或信任。WEA 只会更新所选身份的本次会话绑定及其 #15 规则。", 14, muted));
        var picker = new ComboBox { Margin = new Thickness(0, 12, 0, 10), Padding = new Thickness(8) };
        var choices = candidates.Select(device => new CurrentDeviceChoice { Device = device }).ToArray();
        foreach (var choice in choices) picker.Items.Add(choice);
        if (choices.Length == 1) picker.SelectedIndex = 0;
        root.Children.Add(picker);
        var result = Text("", 13, warning);
        root.Children.Add(result);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = Button("取消");
        cancel.Click += (_, _) => { dialog.DialogResult = false; dialog.Close(); };
        var accept = Button("确认本次连接");
        accept.Click += (_, _) =>
        {
            if (picker.SelectedItem is not CurrentDeviceChoice)
            {
                result.Text = "请选择当前连接。";
                return;
            }
            dialog.DialogResult = true;
            dialog.Close();
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(accept);
        root.Children.Add(buttons);
        dialog.Content = root;
        return dialog.ShowDialog() == true ? (picker.SelectedItem as CurrentDeviceChoice) : null;
    }

    private async Task LoadDevicesAsync(bool refreshSelection = true)
    {
        if (busy || loadingDevices) return;
        loadingDevices = true;
        SetEnabled(false);
        try
        {
            var choices = controller.GetUserDevices()
                .Select(item => new Choice { DeviceId = item.DeviceId, Name = item.Name, Transport = item.Transport })
                .ToArray();
            var preferred = choices.FirstOrDefault(choice => choice.DeviceId == explicitDeviceId);
            if (preferred is null)
            {
                explicitDeviceId = null;
                var active = choices.Length > 0 ? await controller.GetActiveBoundDeviceAsync() : null;
                if (active is { } bound)
                    preferred = choices.FirstOrDefault(choice => choice.DeviceId == bound.DeviceId &&
                        StringComparer.Ordinal.Equals(choice.Transport, bound.Transport));
            }
            populating = true;
            devices.Items.Clear();
            foreach (var choice in choices) devices.Items.Add(choice);
            devices.SelectedItem = preferred;
            populating = false;

            if (choices.Length == 0)
            {
                SetCurrentStatus("尚未登记设备。点击“首次设置”，按步骤确认设备并完成配对。", warning);
                identityState.Text = "设备身份 / 映射：没有当前会话可验证的绑定";
                SetUnknownStatus();
            }
            else if (devices.SelectedItem is Choice selected)
            {
                if (refreshSelection) await RefreshSelectedAsync(selected);
            }
            else
            {
                SetUnknownStatus();
                identityState.Text = "设备身份 / 映射：等待选择设备";
                SetCurrentStatus($"已读取 {choices.Length} 台已登记设备。请选择要检查的设备。", muted);
            }
        }
        catch (Exception error)
        {
            populating = false;
            SetCurrentStatus("读取设备状态失败：" + error.GetBaseException().Message, warning);
        }
        finally
        {
            loadingDevices = false;
            refreshButton.IsEnabled = true;
            SetEnabled(true);
        }
    }

    private async Task RefreshSelectedAsync(Choice selected)
    {
        if (busy || selected is null) return;
        observedDeviceId = Guid.Empty;

        if (String.IsNullOrWhiteSpace(selected.Transport))
        {
            identityState.Text = "设备身份 / 映射：" + controller.MappingState(selected.DeviceId);
            busState.Text = "WEA 认证总线：尚未检查";
            phoneConnectionState.Text = "手机 MQTT：尚未检查";
            phonePermissionState.Text = "手机通知访问 / 监听：尚未检查";
            phoneSubscriptionState.Text = "手机通知转发 / Topic 订阅：尚未检查";
            windowsSubscriptionState.Text = "Windows 通知 Topic：未订阅";
            toastState.Text = "Windows Toast 身份：尚未检查";
            businessState.Text = "业务执行：等待连接";
            activationState.Text = "Toast 点击：尚未发生";
            toggleButton.Content = "等待确认手机";
            SetCurrentStatus("手机断开、连接改变或尚未确认。连接手机后点“确认当前已配对设备”，选择实际连接；已有配对会保留，关闭的通知不会自动开启。", warning);
            SetEnabled(true);
            return;
        }
        busy = true;
        SetEnabled(false);
        SetCurrentStatus("正在核对 #15 映射、认证 MQTT 与手机控制状态…", muted);
        try
        {
            var android = await controller.ReadExistingStatusAsync(selected.DeviceId, selected.Transport);
            if (android is null)
            {
                SetUnknownStatus();
                identityState.Text = "设备身份 / 映射：" + controller.MappingState(selected.DeviceId);
                busState.Text = "WEA 认证总线：" + controller.WindowsBusState;
                toggleButton.Content = "连接并核对通知桥";
                SetCurrentStatus("所选设备尚无可读取的认证会话。可点击下方按钮连接并核对，之后再选择启用或停用。", muted);
                return;
            }
            observedDeviceId = selected.DeviceId;
            identityState.Text = "设备身份 / 映射：" + controller.MappingState(selected.DeviceId);
            busState.Text = "WEA 认证总线：" + controller.WindowsBusState;
            phoneConnectionState.Text = "手机 MQTT：" + (android.MqttEnabled && android.MqttConnected ? "Connected" : "未就绪");
            phonePermissionState.Text = "手机通知访问：" + (android.NotificationAccessGranted ? "已授权" : "未授权") +
                " · 监听绑定：" + (android.ListenerBound ? "已绑定" : "未绑定");
            phoneSubscriptionState.Text = "手机转发开关：" + (android.ForwardingEnabled ? "已启用" : "已关闭") +
                " · 通知 Topic：" + (android.NotificationSubscriptionReady ? "SUBACK 就绪" : "未就绪");
            windowsSubscriptionState.Text = "Windows 通知 Topic：" + (controller.IsWindowsNotificationSubscribed ? "已订阅" : "未订阅");
            toastState.Text = "Windows Toast 身份：" + controller.ToastState;
            businessState.Text = controller.BusinessState;
            activationState.Text = controller.ActivationState;
            SetCurrentStatus(String.IsNullOrEmpty(android.ErrorCode) ? "状态已核验。" : "手机返回状态：" + android.ErrorCode,
                String.IsNullOrEmpty(android.ErrorCode) ? foreground : warning);
            toggleButton.Content = android.ForwardingEnabled ? "停用通知桥" : "启用通知桥";
            toggleButton.ToolTip = android.ForwardingEnabled ? "关闭所选手机的通知读取，并释放 Windows 通知订阅。" : "配置当前 WEA Toast 身份、认证总线和选定手机通知订阅。";
        }
        catch (Exception error)
        {
            identityState.Text = "设备身份 / 映射：" + controller.MappingState(selected.DeviceId);
            busState.Text = "WEA 认证总线：" + controller.WindowsBusState;
            phoneConnectionState.Text = "手机 MQTT：未能取得设备状态响应。";
            phonePermissionState.Text = "手机通知访问 / 监听：状态未知。";
            phoneSubscriptionState.Text = "手机转发 / SUBACK：状态未知。";
            windowsSubscriptionState.Text = "Windows 通知 Topic：" + (controller.IsWindowsNotificationSubscribed ? "已订阅" : "未订阅");
            toastState.Text = "Windows Toast 身份：" + controller.ToastState;
            businessState.Text = controller.BusinessState;
            activationState.Text = controller.ActivationState;
            SetCurrentStatus("未完成：" + FormatFailure(error), warning);
            toggleButton.Content = "重试连接并检查";
        }
        finally
        {
            busy = false;
            SetEnabled(true);
        }
    }

    private async Task ToggleAsync()
    {
        if (busy || devices.SelectedItem is not Choice selected) return;
        if (observedDeviceId != selected.DeviceId)
        {
            busy = true;
            SetEnabled(false);
            try
            {
                await controller.RefreshForUserAsync(selected.DeviceId);
                SetLastOperation("已连接并核对通知桥，未切换手机转发设置。", foreground);
            }
            catch (Exception error)
            {
                SetLastOperation("连接未完成：" + FormatFailure(error), warning);
            }
            finally { busy = false; SetEnabled(true); }
            await RefreshSelectedAsync(selected);
            return;
        }
        busy = true;
        SetEnabled(false);
        operationDeviceId = selected.DeviceId;
        SetLastOperation("最近操作：正在按手机实际状态执行启用或停用…", muted);
        SetCurrentStatus("正在按手机实际状态执行启用或停用…", muted);
#if WEA_Z2R_TEST
        bool stoppedTest = false;
#endif
        try
        {
            var android = await controller.ToggleForUserAsync(selected.DeviceId);
#if WEA_Z2R_TEST
            stoppedTest = !android.ForwardingEnabled && !android.NotificationSubscriptionReady;
#endif
            SetLastOperation("最近操作：" + (android.ForwardingEnabled && android.NotificationSubscriptionReady
                ? "通知转发已启用；手机和 Windows 的订阅状态已确认。"
                : !android.ForwardingEnabled && !android.NotificationSubscriptionReady
                    ? "通知转发已停用；本功能的 Windows 通知订阅已释放。"
                    : "手机返回的启停状态尚未全部就绪。"), android.ErrorCode.Length == 0 ? foreground : warning);
        }
        catch (Exception error)
        {
            SetLastOperation("最近操作：未完成；" + FormatFailure(error), warning);
        }
        finally
        {
            busy = false;
            SetEnabled(true);
#if WEA_Z2R_TEST
            if (stoppedTest) { SetLastOperation("最近操作：测试 Broker 与通知订阅已停止；专用测试 Reverse 映射保留，未删除。", foreground); SetUnknownStatus(); }
            else await RefreshSelectedAsync(selected);
#else
            await RefreshSelectedAsync(selected);
#endif
        }
    }

    private void SetUnknownStatus()
    {
        observedDeviceId = Guid.Empty;
        busState.Text = "WEA 认证总线：未连接";
        phoneConnectionState.Text = "手机 MQTT：尚未检查";
        phonePermissionState.Text = "手机通知访问 / 监听：尚未检查";
        phoneSubscriptionState.Text = "手机通知转发 / Topic 订阅：尚未检查";
        windowsSubscriptionState.Text = "Windows 通知 Topic：未订阅";
        toastState.Text = "Windows Toast 身份：尚未检查";
        businessState.Text = "业务执行：等待通知";
        activationState.Text = "Toast 点击：尚未发生";
        toggleButton.Content = "启用通知桥";
    }

    private static string FormatFailure(Exception error)
        => MqttNotificationControlFeedback.FormatFailure(error);

    private void SetEnabled(bool enabled)
    {
        bool hasSelection = devices.SelectedItem is Choice;
        bool canOperate = devices.SelectedItem is Choice selected && !String.IsNullOrWhiteSpace(selected.Transport);
        devices.IsEnabled = enabled && devices.Items.Count > 0;
        refreshButton.IsEnabled = enabled;
        confirmBindingButton.IsEnabled = enabled && hasSelection;
        toggleButton.IsEnabled = enabled && canOperate;

        if (enabled && hasSelection && !canOperate) toggleButton.Content = "等待 #15 设备绑定";
    }

    private TextBlock AddStatus(Panel panel, string value)
    {
        var row = Text(value, 13, muted);
        row.Margin = new Thickness(0, 7, 0, 0);
        panel.Children.Add(row);
        return row;
    }

    private TextBlock Text(string value, double size, Brush color) => new()
    {
        Text = value,
        FontSize = size,
        Foreground = color,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center
    };

    private Button Button(string value) => new Wpf.Ui.Controls.Button
    {
        Content = value,
        Foreground = foreground,
        Background = (Brush)new BrushConverter().ConvertFromString("#34302D"),
        Padding = new Thickness(14, 9, 14, 9),
        Margin = new Thickness(0, 5, 8, 5),
        Cursor = System.Windows.Input.Cursors.Hand
    };

    private Border Card(UIElement child) => new()
    {
        Background = (Brush)new BrushConverter().ConvertFromString("#242424"),
        CornerRadius = new CornerRadius(14),
        Padding = new Thickness(18),
        Margin = new Thickness(0, 12, 0, 0),
        Child = child
    };
}
