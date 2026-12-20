using System;
using System.IO;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Wea.Core;
using Wea.MqttBus;
using Wea.Notification;

namespace Wea.App;

/// <summary>
/// Explicitly started, authenticated notification test path. Real notification
/// events require an additional per-run Windows opt-in and an Android opt-in.
/// It shares #15's MQTT port lease and has no echo or broker-restart handlers.
/// </summary>
internal sealed class MqttNotificationBridgePage : UserControl, IAsyncDisposable, IMqttNotificationControl
{
    IReadOnlyList<(Guid DeviceId, string Name, string Transport)> IMqttNotificationControl.GetUserDevices() => GetUserDevices();
    Task<MqttNotificationControlProtocol.Status> IMqttNotificationControl.RefreshForUserAsync(Guid id) => RefreshForUserAsync(id);
    Task<MqttNotificationControlProtocol.Status> IMqttNotificationControl.ToggleForUserAsync(Guid id) => ToggleForUserAsync(id);
    bool IMqttNotificationControl.IsWindowsNotificationSubscribed => IsWindowsNotificationSubscribed;
    string IMqttNotificationControl.WindowsBusState => WindowsBusState;
    string IMqttNotificationControl.BusinessState => BusinessState;
    string IMqttNotificationControl.ActivationState => ActivationState;
    string IMqttNotificationControl.ToastState => ToastState;
    string IMqttNotificationControl.MappingState(Guid id) => MappingState(id);



    Task<string> IMqttNotificationControl.PreparePairingAsync(Guid id) => PreparePairingForUserAsync(id);
    void IMqttNotificationControl.RequirePairedDevice(Guid id) { var credentials = ProtectedMqttBusCredentialStore.ReadRequired(id); if (!credentials.HasDevice(id)) throw new InvalidOperationException("该身份没有已配对的 MQTT 设备凭据；未修改会话绑定或 ADB 映射。"); }
    Task<List<AdbDevice>> IMqttNotificationControl.DiscoverDevicesAsync() => Task.Run(() => AdbHostDiscovery.DiscoverRunningServer(3000));
    Task IMqttNotificationControl.ConfirmDeviceAsync(Guid id, string transport, string transportId) => Task.Run(() => portMappings.ConfirmDeviceConnection(id, transport, transportId));
    private const string WindowsClientId = "wea-notification-host";
    private const string NotificationOwnerId = "windows-notification-bridge";
    private static readonly string RequiredHostReplySubscription = "wea/bus/replies/wea-host/+";
    private readonly PortMappingManager portMappings;
    private readonly MqttPublicBusSession publicBus;
    private readonly Brush foreground;
    private readonly Brush muted;
    private readonly Brush warning;
    private readonly ComboBox devicePicker = new();
    private readonly CheckBox syntheticOnly = new();
    private readonly CheckBox allowRealNotifications = new();
    private readonly CheckBox allowNotificationLaunch = new();
    private readonly TextBlock notificationLaunchConsentStatus = new();
    private readonly NotificationLaunchConsent notificationLaunchConsent = new();
    private readonly DeviceCardPins notificationWindowPreferences = new();
    private bool refreshingNotificationLaunchPreference;
    private readonly Button refreshDevicesButton;
    private readonly Button prepareCredentialsButton;
    private readonly Button copyDeviceIdButton;
    private readonly Button copyPairingConfigButton;
    private readonly Button registerToastButton;
    private readonly Button unregisterToastButton;
    private readonly Button startButton;
    private readonly Button stopButton;
    private readonly Button stopPublicBusButton;
    private readonly TextBlock credentialStatus;
    private readonly TextBlock toastRegistrationStatus;
    private readonly TextBlock brokerStatus;
    private readonly TextBlock connectionStatus;
    private readonly TextBlock androidControlStatusText;
    private readonly TextBlock subscriptionStatus;
    private readonly TextBlock businessStatus;
    private readonly TextBlock activationStatus;
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
    private readonly DispatcherTimer refreshTimer;
    private readonly ToastActivationTimeline activationTimeline = new();
    private DispatcherTimer pairingClipboardTimer;
    private string pairingClipboardText;
    private WindowsToastNotificationSink toastSink;
#if WEA_Z2R_TEST
    private WindowsToastNotificationSink localDiagnosticToast;
    private bool localDiagnosticPending;
    private int localDiagnosticGeneration;
    private int localDiagnosticStatusVersion;
#endif
    private bool notificationSubscribed;
    private bool realNotificationSubscription;
    private bool refreshingNotificationDeviceChoices;
    private bool remoteForwardingEnabled;
    private bool remoteForwardingMayBeEnabled;
    private MqttNotificationControlProtocol.Status androidControlStatus;
    private bool suppressRealNotificationConfirmation;
    private Guid currentUserDeviceId;
    private bool unknownControlOutcome;
    private readonly NotificationDeviceOwnership notificationOwnership = new();
    private bool disposed;
    private bool busy;
    private int refreshInFlight;

    private sealed class DeviceChoice
    {
        public Guid DeviceId { get; init; }
        public string Transport { get; init; }
        public string Name { get; init; }
        public override string ToString() => Name + " · " + DeviceId.ToString("N")[..8] + (String.IsNullOrWhiteSpace(Transport) ? " · 等待当前设备确认" : " · " + Transport);
    }

    private readonly AppAppearanceStore appearanceStore;
    internal NotificationChannelFilter ChannelFilter { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WEA", "notification-channel-blocklist-v1.json"));
    public MqttNotificationBridgePage(PortMappingManager portMappingManager, MqttPublicBusSession sharedPublicBus, Brush foreground, Brush muted, Brush warning, AppAppearanceStore appearanceStore)
    {
        this.appearanceStore = appearanceStore;
        portMappings = portMappingManager ?? throw new ArgumentNullException(nameof(portMappingManager));
        publicBus = sharedPublicBus ?? throw new ArgumentNullException(nameof(sharedPublicBus));
        this.foreground = foreground;
        this.muted = muted;
        this.warning = warning;

        var root = new StackPanel();
        var intro = new StackPanel();
        intro.Children.Add(Text("认证 MQTT 通知通道", 19, foreground));
        intro.Children.Add(Text("独立于匿名总线测试页。只接受选定设备的认证 Topic；默认仅处理合成通知。允许真实通知需在 Windows 与 Android 两端分别明确开启。", 13, muted));
        root.Children.Add(Card(intro));

        var deviceCard = new StackPanel();
        deviceCard.Children.Add(Text("已确认的 ADB 设备身份", 17, foreground));
        devicePicker.Margin = new Thickness(0, 8, 0, 8);
        devicePicker.Padding = new Thickness(8);
        devicePicker.SelectionChanged += (_, _) =>
        {
            if (refreshingNotificationDeviceChoices) return;
            RefreshNotificationLaunchPreference();
            UpdateButtons();
        };
        AutomationProperties.SetName(devicePicker, "选择已确认的 MQTT 通知设备身份");
        AutomationProperties.SetAutomationId(devicePicker, "mqttBridgeDevicePicker");
        deviceCard.Children.Add(devicePicker);
        var deviceActions = new WrapPanel();
        refreshDevicesButton = Button("刷新已确认的设备绑定");
        refreshDevicesButton.Click += async (_, _) => await RefreshDevicesAsync();
        prepareCredentialsButton = Button("准备合成凭据");
        AutomationProperties.SetName(prepareCredentialsButton, "为已确认设备准备受保护的合成 MQTT 凭据");
        AutomationProperties.SetAutomationId(prepareCredentialsButton, "mqttBridgePrepareCredentials");
        prepareCredentialsButton.Click += (_, _) => PrepareCredentials();
        copyDeviceIdButton = Button("复制完整逻辑设备 ID");
        AutomationProperties.SetName(copyDeviceIdButton, "复制当前已确认设备的完整逻辑 GUID");
        AutomationProperties.SetAutomationId(copyDeviceIdButton, "mqttBridgeCopyDeviceId");
        copyDeviceIdButton.Click += (_, _) => CopySelectedDeviceId();
        copyPairingConfigButton = Button("复制手机合成配对配置");
        AutomationProperties.SetName(copyPairingConfigButton, "复制当前设备的合成 MQTT 配置到剪贴板，60 秒后按条件清除");
        AutomationProperties.SetAutomationId(copyPairingConfigButton, "mqttBridgeCopyAndroidPairingConfig");
        copyPairingConfigButton.Click += (_, _) => CopyAndroidPairingConfig();
        deviceActions.Children.Add(refreshDevicesButton);
        deviceActions.Children.Add(prepareCredentialsButton);
        deviceActions.Children.Add(copyDeviceIdButton);
        deviceActions.Children.Add(copyPairingConfigButton);
        deviceCard.Children.Add(deviceActions);
        credentialStatus = Text("凭据：启用通知桥时将准备并核验 WEA 与选定设备的合成账号。", 13, muted);
        credentialStatus.Margin = new Thickness(0, 8, 0, 0);
        deviceCard.Children.Add(credentialStatus);
        deviceCard.Children.Add(Text("仅用于受控设备联调。配置经 Windows 当前用户 Credential Manager 读取，Android 显式粘贴后由 Android Keystore 加密保存；剪贴板 60 秒后仅在内容未被替换时清除。", 12, muted));
        root.Children.Add(Card(deviceCard));

        var toastCard = new StackPanel();
        toastCard.Children.Add(Text("Windows Toast 身份", 17, foreground));
        toastRegistrationStatus = Text("正在检查当前用户 Toast 注册…", 13, muted);
        toastRegistrationStatus.Margin = new Thickness(0, 7, 0, 5);
        toastCard.Children.Add(toastRegistrationStatus);
        var toastActions = new WrapPanel();
        registerToastButton = Button("注册当前用户 Toast 快捷方式");
        registerToastButton.Click += (_, _) => RegisterToastIdentity();
        AutomationProperties.SetName(registerToastButton, "为当前用户注册 WEA 合成 Toast 身份快捷方式");
        AutomationProperties.SetAutomationId(registerToastButton, "mqttBridgeRegisterToastIdentity");
        unregisterToastButton = Button("撤销 Toast 注册");
        unregisterToastButton.Click += (_, _) => UnregisterToastIdentity();
        AutomationProperties.SetName(unregisterToastButton, "撤销当前用户 WEA 合成 Toast 身份快捷方式");
        AutomationProperties.SetAutomationId(unregisterToastButton, "mqttBridgeUnregisterToastIdentity");
        toastActions.Children.Add(registerToastButton);
        toastActions.Children.Add(unregisterToastButton);
        toastCard.Children.Add(toastActions);
        toastCard.Children.Add(Text("开启时更新当前用户的牛马通知快捷方式；不会覆盖同名的其他程序，可在本页撤销。", 12, muted));
#if WEA_Z2R_TEST
        var localToastActions = new WrapPanel();
        var showLocalToast = Button("显示本机固定合成 Toast");
        AutomationProperties.SetAutomationId(showLocalToast, "localSyntheticToastShow");
        showLocalToast.Click += async (_, _) => await ShowLocalSyntheticToastAsync();
        var clearLocalToast = Button("结束本机 Toast 测试");
        AutomationProperties.SetAutomationId(clearLocalToast, "localSyntheticToastStop");
        clearLocalToast.Click += (_, _) => StopLocalSyntheticToast();
        localToastActions.Children.Add(showLocalToast);
        localToastActions.Children.Add(clearLocalToast);
        toastCard.Children.Add(localToastActions);
        toastCard.Children.Add(Text("本机固定数据；不连接手机或总线。点击进入既有分发入口后，设备身份门会拒绝虚拟来源。", 12, muted));
        var clipboardTest = Button("发送固定合成文本（测试）");
        clipboardTest.Click += async (_, _) =>
        {
            if (devicePicker.SelectedItem is not DeviceChoice selected) { UpdateBusinessStatus("请先确认测试设备。", true); return; }
            clipboardTest.IsEnabled = false;
            try { await publicBus.SendSyntheticClipboardAsync(selected.DeviceId, selected.Transport); UpdateBusinessStatus("已提交固定合成文本；手机接收状态需另行确认。", false); }
            catch (Exception) { UpdateBusinessStatus("合成文本发送失败；请确认测试设备及当前会话。", true); }
            finally { clipboardTest.IsEnabled = true; }
        };
        toastCard.Children.Add(clipboardTest);
        var pngTest = Button("发送固定合成图片（测试）");
        pngTest.Click += async (_, _) =>
        {
            if (devicePicker.SelectedItem is not DeviceChoice selected) { UpdateBusinessStatus("请先确认测试设备。", true); return; }
            pngTest.IsEnabled = false;
            try { await publicBus.SendSyntheticClipboardAsync(selected.DeviceId, selected.Transport, png: true); UpdateBusinessStatus("已提交固定合成图片；手机接收状态需另行确认。", false); }
            catch (Exception) { UpdateBusinessStatus("合成图片发送失败；请确认测试设备及当前会话。", true); }
            finally { pngTest.IsEnabled = true; }
        };
        toastCard.Children.Add(pngTest);
#endif
        root.Children.Add(Card(toastCard));

        var modeCard = new StackPanel();
        syntheticOnly.Content = Text("我确认本次只发送固定合成通知，不读取或转发真实通知", 13, foreground);
        syntheticOnly.Foreground = foreground;
        AutomationProperties.SetName(syntheticOnly, "确认仅运行合成通知 MQTT 业务模式");
        AutomationProperties.SetAutomationId(syntheticOnly, "mqttBridgeSyntheticOnlyConsent");
        syntheticOnly.Checked += (_, _) =>
        {
            if (allowRealNotifications.IsChecked == true) allowRealNotifications.IsChecked = false;
            UpdateButtons();
        };
        syntheticOnly.Unchecked += (_, _) => UpdateButtons();
        modeCard.Children.Add(syntheticOnly);

        allowRealNotifications.Content = Text("允许该已认证 Android 设备转发真实通知（手机端仍须单独开启转发）", 13, foreground);
        allowRealNotifications.Foreground = foreground;
        AutomationProperties.SetName(allowRealNotifications, "允许所选已认证 Android 设备转发真实通知；Android 通知转发仍须显式开启");
        AutomationProperties.SetAutomationId(allowRealNotifications, "mqttBridgeAllowRealNotifications");
        allowRealNotifications.Checked += (_, _) =>
        {
            if (syntheticOnly.IsChecked == true) syntheticOnly.IsChecked = false;
            UpdateButtons();
        };
        allowRealNotifications.Unchecked += (_, _) => UpdateButtons();
        modeCard.Children.Add(allowRealNotifications);
        allowNotificationLaunch.Content = Text("点击通知直接打开来源 App（默认开启）", 13, foreground);
        allowNotificationLaunch.Foreground = foreground;
        AutomationProperties.SetAutomationId(allowNotificationLaunch, "notificationLaunchConsent");
        allowNotificationLaunch.Click += (_, _) =>
        {
            if (refreshingNotificationLaunchPreference) return;
            try { notificationLaunchConsent.SetEnabled(SelectedDeviceId(), allowNotificationLaunch.IsChecked == true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                UpdateBusinessStatus("未能保存通知跳转偏好，请检查 Windows 用户配置目录。", true);
            }
            RefreshNotificationLaunchPreference();
            UpdateNotificationLaunchConsentStatus();
        };
        modeCard.Children.Add(allowNotificationLaunch);
        notificationLaunchConsentStatus.Foreground = muted;
        notificationLaunchConsentStatus.TextWrapping = TextWrapping.Wrap;
        modeCard.Children.Add(notificationLaunchConsentStatus);
        UpdateNotificationLaunchConsentStatus();
        var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        startButton = Button("启用 MQTT 通知桥");
        AutomationProperties.SetName(startButton, "启用所选已确认设备的认证 MQTT 通知桥");
        AutomationProperties.SetAutomationId(startButton, "mqttBridgeStart");
        startButton.Click += async (_, _) => await StartAsync();
        stopButton = Button("停用通知业务");
        AutomationProperties.SetName(stopButton, "停用认证 MQTT 通知业务订阅");
        AutomationProperties.SetAutomationId(stopButton, "mqttBridgeStop");
        stopButton.Click += async (_, _) => await StopAsync();
        stopButton.IsEnabled = false;
        stopPublicBusButton = Button("停止公共 MQTT 会话");
        AutomationProperties.SetName(stopPublicBusButton, "停止共享认证 MQTT Broker 与连接");
        AutomationProperties.SetAutomationId(stopPublicBusButton, "mqttPublicBusStop");
        stopPublicBusButton.Click += async (_, _) => await StopPublicBusAsync();
        stopPublicBusButton.IsEnabled = false;
        actions.Children.Add(startButton);
        actions.Children.Add(stopButton);
        actions.Children.Add(stopPublicBusButton);
        modeCard.Children.Add(actions);
        root.Children.Add(Card(modeCard));

        brokerStatus = Text("Broker：已停止；未监听端口。", 14, muted);
        connectionStatus = Text("MQTT Connected：否。", 14, muted);
        androidControlStatusText = Text("Android 通知权限 / 监听 / 订阅：尚未检查。", 14, muted);
        subscriptionStatus = Text("订阅就绪：否。", 14, muted);
        businessStatus = Text("业务执行：等待固定合成通知。", 14, muted);
        activationStatus = Text("Toast 点击：尚未发生。点击不代表目标 Android 应用已启动。", 13, muted);
        var statusCard = new StackPanel();
        statusCard.Children.Add(Text("运行状态", 18, foreground));
        foreach (var item in new[] { brokerStatus, connectionStatus, androidControlStatusText, subscriptionStatus, businessStatus, activationStatus })
        {
            item.Margin = new Thickness(0, 7, 0, 0);
            statusCard.Children.Add(item);
        }
        root.Children.Add(Card(statusCard));
        root.Children.Add(Card(Text("安全边界", 16, foreground)));
        root.Children.Add(Card(Text("认证身份来自 Windows Credential Manager 中按 WEA 逻辑设备 ID 绑定的账号。客户端 ID 和客户端自报字段不用于身份授权。匿名模式和本页认证模式共用同一端口租约，不能同时启动。", 13, muted)));
        Content = root;

        refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
        refreshTimer.Tick += (_, _) => _ = RefreshClientsAsync();
        refreshTimer.Start();
        UpdateButtons();
        _ = RefreshDevicesAsync();
    }

    private void RegisterToastIdentity()
    {
        if (disposed || busy || HasActiveResources) return;
        string path = WindowsToastAppRegistration.ShortcutPath;
        var answer = MessageBox.Show(Window.GetWindow(this),
            "将为当前 Windows 用户创建一个 WEA 开始菜单快捷方式，以启用未打包桌面应用的 Toast 身份。\n\n" + path +
            "\n\n仅创建这一条快捷方式；若目标已存在且不属于当前 WEA.exe，将拒绝覆盖。可通过本页撤销。是否继续？",
            "注册 WEA Toast 身份", MessageBoxButton.YesNo, MessageBoxImage.Information);
        if (answer != MessageBoxResult.Yes) return;
        try
        {
            bool created = WindowsToastAppRegistration.RegisterCurrentUser();
            toastRegistrationStatus.Text = created ? "Toast 注册：已创建当前用户快捷方式。" : "Toast 注册：当前 WEA.exe 已注册。";
            toastRegistrationStatus.Foreground = foreground;
        }
        catch (Exception error)
        {
            toastRegistrationStatus.Text = "Toast 注册失败；没有覆盖现有快捷方式。";
            toastRegistrationStatus.Foreground = warning;
            activationStatus.Text = error.GetBaseException().Message;
        }
        UpdateButtons();
    }

    private void UnregisterToastIdentity()
    {
        if (disposed || busy || HasActiveResources) return;
        var answer = MessageBox.Show(Window.GetWindow(this),
            "仅删除当前用户开始菜单中目标和 AUMID 均匹配当前 WEA.exe 的合成 Toast 快捷方式。是否撤销？",
            "撤销 WEA Toast 注册", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;
        try
        {
            bool removed = WindowsToastAppRegistration.UnregisterCurrentUser();
            toastRegistrationStatus.Text = removed ? "Toast 注册：已撤销当前用户快捷方式。" : "Toast 注册：快捷方式已不存在。";
            toastRegistrationStatus.Foreground = muted;
        }
        catch (Exception error)
        {
            toastRegistrationStatus.Text = "Toast 撤销未完成；没有删除不匹配的快捷方式。";
            toastRegistrationStatus.Foreground = warning;
            activationStatus.Text = error.GetBaseException().Message;
        }
        UpdateButtons();
    }

    public bool HasActiveResources => notificationSubscribed || remoteForwardingEnabled || remoteForwardingMayBeEnabled || busy
#if WEA_Z2R_TEST
        || localDiagnosticPending || localDiagnosticToast is not null
#endif
        ;

#if WEA_Z2R_TEST
    private async Task ShowLocalSyntheticToastAsync()
    {
        if (disposed || busy || localDiagnosticPending || localDiagnosticToast is not null || toastSink is not null || publicBus.HasActiveResources)
        {
            SetActivationStatus("本机 Toast 测试不可启动：请先结束当前测试或公共会话。", true);
            return;
        }
        int generation = ++localDiagnosticGeneration;
        int statusVersion = localDiagnosticStatusVersion;
        string localStage = "prepare.synthetic-device";
        localDiagnosticPending = true;
        UpdateButtons();
        try
        {
            Guid syntheticDevice;
            do { syntheticDevice = Guid.NewGuid(); }
            while (portMappings.GetDeviceProfiles().Any(profile => profile.DeviceId == syntheticDevice));
            localStage = "prepare.toast-sink";
            localDiagnosticToast = new WindowsToastNotificationSink(syntheticDevice, request =>
            {
                localDiagnosticStatusVersion++;
                if (SelectedDeviceId() == request.DeviceId) { SetActivationStatus("本机测试身份与当前选择冲突；未分发。", true); return; }
                OnToastActivated(request);
            }, stage => Volatile.Write(ref localStage, stage), hresult => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (generation != localDiagnosticGeneration || disposed) return;
                localDiagnosticStatusVersion++;
                SetActivationStatus("本机 Toast 系统失败：阶段=show.failed-event；HResult=0x" + unchecked((uint)hresult).ToString("X8") + "；" + (localDiagnosticToast?.LocalSafeDiagnostic ?? "系统状态不可用"), true);
            })));
            localStage = "prepare.fixed-event";
            var value = new NotificationEvent(Guid.NewGuid(), "org.wea.syntheticnotificationtest", "WEA 本机合成测试", "固定测试通知", "点击后验证 WEA 分发门控", false);
            localStage = "prepare.submit";
            bool submitted = await localDiagnosticToast.DeliverAsync(value, DateTimeOffset.UtcNow.AddMinutes(2), CancellationToken.None);
            if (generation != localDiagnosticGeneration) return;
            if (!submitted) ReleaseLocalSyntheticToast();
            if (statusVersion == localDiagnosticStatusVersion)
                SetActivationStatus(submitted ? "本机固定 Toast 已提交；横幅可见和点击需分别观察。\n" + localDiagnosticToast.LocalSafeDiagnostic : "Toast 未提交；阶段=" + Volatile.Read(ref localStage), !submitted);
            else if (!submitted)
                SetActivationStatus(activationStatus.Text + "；Toast 提交未成功。", true);
        }
        catch (Exception error)
        {
            if (generation == localDiagnosticGeneration)
            {
                string safeDiagnostic = localDiagnosticToast?.LocalSafeDiagnostic;
                ReleaseLocalSyntheticToast();
                Exception actual = error.GetBaseException();
                string details = "阶段=" + Volatile.Read(ref localStage) + "；类型=" + actual.GetType().FullName + "；HResult=0x" + unchecked((uint)actual.HResult).ToString("X8");
                if (!String.IsNullOrEmpty(safeDiagnostic)) details += "；" + safeDiagnostic;
                if (statusVersion == localDiagnosticStatusVersion)
                    SetActivationStatus("本机 Toast 测试失败：" + details, true);
                else
                    SetActivationStatus(activationStatus.Text + "；Toast 测试失败：" + details, true);
            }
        }
        finally
        {
            if (generation == localDiagnosticGeneration) localDiagnosticPending = false;
            UpdateButtons();
        }
    }

    private void ReleaseLocalSyntheticToast()
    {
        localDiagnosticToast?.Dispose();
        localDiagnosticToast = null;
    }

    private void StopLocalSyntheticToast()
    {
        if (localDiagnosticToast is null && !localDiagnosticPending) return;
        localDiagnosticGeneration++;
        localDiagnosticPending = false;
        ReleaseLocalSyntheticToast();
        SetActivationStatus("本机 Toast 测试已结束。", false);
        UpdateButtons();
    }
#endif

    internal IReadOnlyList<(Guid DeviceId, string Name, string Transport)> GetUserDevices()
    {
        var profiles = portMappings.GetDeviceProfiles().ToDictionary(profile => profile.DeviceId);
        var bound = portMappings.GetBoundDevices().GroupBy(device => device.DeviceId)
            .ToDictionary(group => group.Key, group => group.Count() == 1 ? group.Single().Transport : null);
        return profiles.Values
            .Select(profile => (DeviceId: profile.DeviceId, Name: profile.Name,
                Transport: bound.TryGetValue(profile.DeviceId, out string transport) ? transport : null))
            .OrderBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(device => device.Transport, StringComparer.Ordinal)
            .ToArray();
    }

    internal enum ForwardingResumeResult { NotResumed, Resumed, ToastIdentityMissing, ToastIdentityUnavailable }

    internal async Task<ForwardingResumeResult> ResumeAlreadyEnabledAsync(Guid deviceId, string transport, Func<bool> stillCurrent)
    {
        await lifecycleGate.WaitAsync();
        try
        {
            bool CanProceed() => !disposed && !busy && stillCurrent() &&
                publicBus.IsConnectedForDevice(deviceId) && StringComparer.Ordinal.Equals(publicBus.Transport, transport);
            if (!CanProceed()) return ForwardingResumeResult.NotResumed;
            // Background recovery never turns on phone forwarding or creates a new Toast identity.
            try
            {
                if (!WindowsToastAppRegistration.IsCurrentUserRegistered()) return ForwardingResumeResult.ToastIdentityMissing;
            }
            catch (Exception error)
            {
                System.Diagnostics.Debug.WriteLine("Cannot verify WEA Toast identity: " + error.GetType().Name);
                return ForwardingResumeResult.ToastIdentityUnavailable;
            }
            var status = await RequestAndroidControlAsync(deviceId, MqttNotificationControlProtocol.Action.Status);
            if (!CanProceed() || !MqttNotificationControlProtocol.CanResumeForwarding(status)) return ForwardingResumeResult.NotResumed;
            notificationOwnership.RequireSelection(deviceId, notificationSubscribed || notificationOwnership.Owner != Guid.Empty);
            // Recovery had already authenticated this exact bound phone. Load
            // its persisted preference before the first resumed Toast can activate.
            await RefreshDevicesAsync((deviceId,transport));
            if (!CanProceed()) return ForwardingResumeResult.NotResumed;
            var existing = notificationSubscribed;
            try
            {
                await EnsureNotificationSubscriptionAsync(new DeviceChoice { DeviceId = deviceId, Transport = transport },
                    acceptRealNotifications: true);
                if (CanProceed())
                {
                    remoteForwardingEnabled = true;
                    remoteForwardingMayBeEnabled = true;
                    androidControlStatus = status;
                    UpdateAndroidControlStatus(status);
                    return ForwardingResumeResult.Resumed;
                }
            }
            catch
            {
                if (!existing) await ReleaseFailedResumeAsync();
                throw;
            }
            if (!existing) await ReleaseFailedResumeAsync();
            return ForwardingResumeResult.NotResumed;
        }
        finally { lifecycleGate.Release(); }
    }


    internal async Task<bool> SuspendForUsbLossAsync(Guid deviceId, Func<bool> stillCurrent)
    {
        await lifecycleGate.WaitAsync();
        try
        {
            if (!stillCurrent() || disposed || busy ||
                (notificationOwnership.Owner != Guid.Empty && notificationOwnership.Owner != deviceId)) return false;
            var failures = await StopNotificationModuleCoreAsync(disablePhone: false);
            if (failures.Count > 0) throw new AggregateException("Cannot retire the stale local notification subscription.", failures);
            return true;
        }
        finally { lifecycleGate.Release(); }
    }
    private async Task ReleaseFailedResumeAsync()
    {
        var failures = await StopNotificationModuleCoreAsync(disablePhone: false);
        if (failures.Count > 0)
            throw new AggregateException("Notification resume cleanup reported failures.", failures);
    }

    internal async Task<MqttNotificationControlProtocol.Status> RefreshForUserAsync(Guid deviceId)
    {
        await lifecycleGate.WaitAsync();
        try
        {
            if (disposed) throw new ObjectDisposedException(nameof(MqttNotificationBridgePage));
            return await RefreshForUserCoreAsync(deviceId);
        }
        finally { lifecycleGate.Release(); }
    }

    private async Task<MqttNotificationControlProtocol.Status> RefreshForUserCoreAsync(Guid deviceId)
    {

        var selected = await SelectUserDeviceAsync(deviceId);
        await EnsureUserBusReadyAsync(selected);
        androidControlStatus = await RequestAndroidControlAsync(selected.DeviceId, MqttNotificationControlProtocol.Action.Status);
        if (androidControlStatus.ForwardingEnabled) notificationOwnership.Claim(selected.DeviceId);
        remoteForwardingEnabled = androidControlStatus.ForwardingEnabled;
        remoteForwardingMayBeEnabled = androidControlStatus.ForwardingEnabled;
        UpdateAndroidControlStatus(androidControlStatus);
        if (MqttNotificationControlProtocol.CanResumeForwarding(androidControlStatus))
        {
            EnsureToastRegistrationForEnable();
            await EnsureNotificationSubscriptionAsync(selected, acceptRealNotifications: true);
            businessStatus.Text = "业务执行：通知转发与两端订阅已就绪；等待实际业务消息。";
            businessStatus.Foreground = muted;
        }
        return androidControlStatus;
    }

    internal async Task<MqttNotificationControlProtocol.Status> ToggleForUserAsync(Guid deviceId)
    {

        await SelectUserDeviceAsync(deviceId);
        await RefreshForUserAsync(deviceId);

        if (androidControlStatus?.ForwardingEnabled == true)
        {
            await StopAsync();
            if (remoteForwardingEnabled || notificationSubscribed)
                throw new InvalidOperationException("停用尚未完成：" + brokerStatus.Text);
            return androidControlStatus;
        }

        suppressRealNotificationConfirmation = true;
        try
        {
            syntheticOnly.IsChecked = false;
            allowRealNotifications.IsChecked = true;
            await StartAsync();
            if (!remoteForwardingEnabled || !notificationSubscribed)
                throw new InvalidOperationException("启用尚未完成：" + brokerStatus.Text);
        }
        finally { suppressRealNotificationConfirmation = false; }
        return androidControlStatus;
    }

    async Task<(Guid DeviceId, string Transport)?> IMqttNotificationControl.GetActiveBoundDeviceAsync()
    {
        if (disposed || !publicBus.IsConnected) return null;
        var deviceId = publicBus.DeviceId;
        var transport = publicBus.Transport;
        var connection = publicBus.Connection;
        if (deviceId == Guid.Empty || String.IsNullOrWhiteSpace(transport) || connection is null) return null;
        bool current;
        try
        {
            current = await Task.Run(() =>
            {
                var inventory = AdbHostDiscovery.DiscoverRunningServer(3000);
                return portMappings.TryResolveCurrentTransport(deviceId, inventory, out var bound) &&
                    StringComparer.Ordinal.Equals(bound, transport);
            });
        }
        catch (Exception error) when (error is IOException or System.Net.Sockets.SocketException or TimeoutException or InvalidOperationException)
        {
            return null; // Profiles can still be shown if the ADB verifier was unavailable.
        }
        return current && !disposed && publicBus.IsConnectedForDevice(deviceId) &&
            ReferenceEquals(connection, publicBus.Connection) && StringComparer.Ordinal.Equals(transport, publicBus.Transport)
            ? (deviceId, transport) : null;
    }

    async Task<MqttNotificationControlProtocol.Status> IMqttNotificationControl.ReadExistingStatusAsync(Guid deviceId, string transport)
    {
        await lifecycleGate.WaitAsync();
        try
        {
            var connection = publicBus.Connection;
            bool Current() => !disposed && !busy && connection != null && ReferenceEquals(connection, publicBus.Connection) &&
                publicBus.IsConnectedForDevice(deviceId) && StringComparer.Ordinal.Equals(publicBus.Transport, transport);
            if (!Current()) return null;
            var inventory = await Task.Run(() => AdbHostDiscovery.DiscoverRunningServer(3000));
            if (!Current() || !portMappings.TryResolveCurrentTransport(deviceId, inventory, out var bound) ||
                !StringComparer.Ordinal.Equals(bound, transport)) return null;
            var observed = await RequestAndroidControlAsync(deviceId, MqttNotificationControlProtocol.Action.Status, Current);
            return Current() ? observed : null;
        }
        finally { lifecycleGate.Release(); }
    }

    // Card status is observational: unlike RefreshForUserAsync, it does not
    // start a bus, bind a profile, register Toast or resume a subscription.
    internal async Task<CardNotificationState> ReadDeviceCardStatusAsync(Guid deviceId, string transport, Func<bool> stillCurrent)
    {
        await lifecycleGate.WaitAsync();
        try
        {
            bool Current() => !disposed && !busy && stillCurrent() &&
                publicBus.IsConnectedForDevice(deviceId) && StringComparer.Ordinal.Equals(publicBus.Transport, transport);
            if (!Current()) return CardNotificationState.WaitingForBus;
            var status = await RequestAndroidControlAsync(deviceId, MqttNotificationControlProtocol.Action.Status, Current);
            if (!Current()) return CardNotificationState.WaitingForBus;
            return GetCardNotificationState(deviceId, status);
        }
        finally { lifecycleGate.Release(); }
    }

    private DeviceChoice FindCardNotificationChoice(Guid deviceId, string transport) =>
        devicePicker.Items.OfType<DeviceChoice>().SingleOrDefault(choice =>
            choice.DeviceId == deviceId && StringComparer.Ordinal.Equals(choice.Transport, transport));

    private CardNotificationState GetCardNotificationState(Guid deviceId, MqttNotificationControlProtocol.Status status)
    {
        if (unknownControlOutcome && notificationOwnership.Owner == deviceId) return CardNotificationState.OutcomeUnknown;
        if (!status.NotificationAccessGranted || !status.ListenerBound) return CardNotificationState.PermissionRequired;
        if (!status.MqttEnabled || !status.MqttConnected || !String.IsNullOrEmpty(status.ErrorCode)) return CardNotificationState.Error;
        if (!status.ForwardingEnabled) return CardNotificationState.Off;
        return MqttNotificationControlProtocol.CanResumeForwarding(status) &&
            notificationSubscribed && realNotificationSubscription && notificationOwnership.Owner == deviceId
            ? CardNotificationState.On : CardNotificationState.AndroidOnly;
    }

    internal async Task<CardNotificationState> SetDeviceCardForwardingAsync(Guid deviceId, string transport, string epoch, bool enable, Func<bool> stillCurrent)
    {
        await lifecycleGate.WaitAsync();
        bool markedBusy = false;
        bool newSubscription = false;
        bool enableSent = false;
        try
        {
            bool Current() => !disposed && stillCurrent() && publicBus.IsConnectedForDevice(deviceId) &&
                StringComparer.Ordinal.Equals(transport, publicBus.Transport);
            if (!Current() || busy) return CardNotificationState.WaitingForBus;
            notificationOwnership.RequireSelection(deviceId, notificationOwnership.Owner != Guid.Empty || notificationSubscribed);
            // A card click selects an authenticated transport, but it does not
            // grant consent to launch apps. Align the existing device chooser
            // to that exact bound pair so both entry points use the same gate.
            var choice = FindCardNotificationChoice(deviceId, transport);
            if (choice is null)
            {
                await RefreshDevicesAsync();
                choice = FindCardNotificationChoice(deviceId, transport);
            }
            if (choice is null || !Current()) return CardNotificationState.WaitingForBus;
            devicePicker.SelectedItem = choice;
            busy = markedBusy = true;
            UpdateButtons();

            var status = await RequestAndroidControlAsync(deviceId, MqttNotificationControlProtocol.Action.Status, Current);
            if (!Current()) return CardNotificationState.WaitingForBus;
            var observed = GetCardNotificationState(deviceId, status);
            if (CardNotificationAction.DesiredState(observed) != enable) return observed;

            if (!enable)
            {
                // An explicit disable applies only to the confirmed current user device.
                remoteForwardingEnabled = true;
                remoteForwardingMayBeEnabled = true;
                var failures = await StopNotificationModuleCoreAsync(stillCurrent: Current, expectedEpoch: epoch);
                if (unknownControlOutcome) return CardNotificationState.OutcomeUnknown;
                if (failures.Count > 0) throw new AggregateException(failures);
                businessStatus.Text = "通知转发已停止。";
                return GetCardNotificationState(deviceId, androidControlStatus);
            }

            if (notificationSubscribed && !realNotificationSubscription)
                throw new InvalidOperationException("请先退出合成通知测试，再开启真实通知转发。");
            EnsureToastRegistrationForEnable();
            newSubscription = !notificationSubscribed;
            await EnsureNotificationSubscriptionAsync(new DeviceChoice { DeviceId = deviceId, Transport = transport }, acceptRealNotifications: true);
            await EnablePhoneForwardingAsync(deviceId, Current, () => enableSent = true, epoch);
            businessStatus.Text = "通知转发已开启，等待手机通知。";
            refreshTimer.Start();
            return GetCardNotificationState(deviceId, androidControlStatus);
        }
        catch (NotificationOutcomeUnknownException) { return CardNotificationState.OutcomeUnknown; }
        catch
        {
            // A stale target before publish must leave Android's preference alone.
            // After publish, retain the owned subscription rather than guessing the outcome.
            if (newSubscription && !enableSent)
                await StopNotificationModuleCoreAsync(disablePhone: false);
            throw;
        }
        finally
        {
            if (markedBusy) { busy = false; UpdateButtons(); }
            lifecycleGate.Release();
        }
    }

    internal MqttNotificationControlProtocol.Status CurrentAndroidControlStatus => androidControlStatus;
    internal bool IsWindowsNotificationSubscribed => notificationSubscribed;
    internal string WindowsBusState => !publicBus.HasActiveResources ? "未启动" : publicBus.IsConnected ? "WEA 已认证连接" : "正在连接或重连";
    internal string BusinessState => businessStatus.Text;
    internal string ActivationState => activationStatus.Text;
    internal string ToastState
    {
        get
        {
            try { return WindowsToastAppRegistration.IsCurrentUserRegistered() ? "WEA Toast 身份已注册" : "WEA Toast 身份待注册"; }
            catch (Exception error) { return "Toast 注册冲突：" + error.GetBaseException().Message; }
        }
    }

    internal string MappingState(Guid deviceId)
    {
        var rules = portMappings.GetRules().Where(rule => rule.DeviceId == deviceId && rule.IsMqttPreset).ToArray();
        if (rules.Length != 1) return rules.Length == 0 ? "未找到 #15 MQTT Reverse 预置" : "存在重复 #15 MQTT Reverse 预置";
        var rule = rules[0];
        var state = portMappings.GetStatus(rule.Id);
        return $"#15 MQTT Reverse：{(rule.DesiredEnabled ? "期望启用" : "按需启用")} · {state.State} · {state.Message}";
    }

    private async Task<DeviceChoice> SelectUserDeviceAsync(Guid deviceId)
    {
        notificationOwnership.RequireSelection(deviceId, notificationOwnership.Owner != Guid.Empty || notificationSubscribed || remoteForwardingEnabled || remoteForwardingMayBeEnabled);
        await RefreshDevicesAsync();
        var selected = (devicePicker.Items.Cast<object>().OfType<DeviceChoice>())
            .SingleOrDefault(choice => choice.DeviceId == deviceId);
        if (selected is null) throw new InvalidOperationException("未找到所选的 #15 设备身份档案。");
        devicePicker.SelectedItem = selected;
        if (currentUserDeviceId != deviceId) { androidControlStatus = null; UpdateAndroidControlStatus(null); }
        currentUserDeviceId = deviceId;
        return selected;
    }

    private async Task EnsureUserBusReadyAsync(DeviceChoice selected)
    {
        if (selected is null) throw new InvalidOperationException("没有选择已登记设备。");
        if (String.IsNullOrWhiteSpace(selected.Transport)) throw new InvalidOperationException("该身份已登记，但当前 Android 连接尚未由 #15 transport_id 确认；请在开发者选项中完成当前会话绑定。");
        ProtectedMqttBusCredentialStore.Snapshot credentials;
        try { credentials = ProtectedMqttBusCredentialStore.ReadRequired(selected.DeviceId); }
        catch (InvalidOperationException error) when (error.Message.Contains("not configured", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("首次配对尚未完成：请在开发者选项中准备 WEA 与该设备的认证凭据，并在 Android 伴侣中保存对应配置。", error);
        }
        if (!credentials.HasDevice(selected.DeviceId)) throw new InvalidOperationException("首次配对尚未完成：所选设备缺少受保护的 MQTT 身份凭据。");
        await publicBus.EnsureStartedAsync(selected.DeviceId, selected.Transport);
        if (!publicBus.IsConnectedForDevice(selected.DeviceId)) throw new InvalidOperationException("WEA 本机认证 MQTT 会话未就绪。");
    }

    private async Task<MqttNotificationControlProtocol.Status> RequestAndroidControlAsync(Guid deviceId, MqttNotificationControlProtocol.Action action, Func<bool> stillCurrent = null, Action onSend = null, string expectedEpoch = null)
    {
        var service = publicBus.Connection ?? throw new InvalidOperationException("WEA 认证 MQTT 会话尚未连接。");
        string topic = $"wea/devices/{deviceId:D}/commands";
        try {
            var result = await NotificationControlRequest.ExecuteAsync(deviceId, action,
                async (id, requested) => {
                    if (stillCurrent != null)
                    {
                        if (!stillCurrent()) throw new OperationCanceledException();
                        if (requested != MqttNotificationControlProtocol.Action.Status)
                        {
                            await NotificationControlRequest.RequireCurrentMutationTargetAsync(stillCurrent, async () =>
                            {
                                var inventory = await Task.Run(() => AdbHostDiscovery.DiscoverRunningServer(3000));
                                return ReferenceEquals(publicBus.Connection, service) &&
                                    portMappings.TryResolveCurrentTransport(id, inventory, out var confirmed) &&
                                    StringComparer.Ordinal.Equals(confirmed, publicBus.Transport) &&
                                    inventory.Count(item => item != null && item.State == "device" &&
                                        item.Transport == confirmed && item.TransportId == expectedEpoch) == 1;
                            });
                        }
                    }
                    if (stillCurrent != null && !stillCurrent()) throw new OperationCanceledException();
                    if (requested != MqttNotificationControlProtocol.Action.Status) unknownControlOutcome = false;
                    if (requested == action) onSend?.Invoke();
                    var response = await service.RequestAsync(topic, MqttNotificationControlProtocol.EncodeRequest(requested), TimeSpan.FromSeconds(requested == MqttNotificationControlProtocol.Action.Status ? 5 : 15), id.ToString("D"));
                    return MqttNotificationControlProtocol.ReadStatus(response, id);
                },
                async id => { var devices = await Task.Run(() => AdbHostDiscovery.DiscoverRunningServer(3000)); return publicBus.IsConnectedForDevice(id) && portMappings.TryResolveCurrentTransport(id, devices, out var current) && StringComparer.Ordinal.Equals(current, publicBus.Transport); });
            var currentDevices = await Task.Run(() => AdbHostDiscovery.DiscoverRunningServer(3000));
            if (!publicBus.IsConnectedForDevice(deviceId) || !portMappings.TryResolveCurrentTransport(deviceId, currentDevices, out var current) || !StringComparer.Ordinal.Equals(current, publicBus.Transport))
                throw new InvalidOperationException("操作回复后设备连接已变化；请重新确认并查看当前状态。");
            return result;
        } catch (NotificationOutcomeUnknownException) { unknownControlOutcome = true; throw; }
    }
    private void UpdateAndroidControlStatus(MqttNotificationControlProtocol.Status value)
    {
        if (value is null)
        {
            androidControlStatusText.Text = "Android 通知权限 / 监听 / 订阅：尚未检查。";
            androidControlStatusText.Foreground = muted;
            return;
        }
        string readiness = "Android MQTT：" + (value.MqttEnabled && value.MqttConnected ? "已连接" : "未就绪") +
            "；通知访问：" + (value.NotificationAccessGranted ? "已授权" : "未授权") +
            "；监听绑定：" + (value.ListenerBound ? "已绑定" : "未绑定") +
            "；转发订阅：" + (value.NotificationSubscriptionReady ? "就绪" : "未就绪") +
            "；转发开关：" + (value.ForwardingEnabled ? "已启用" : "已关闭");
        if (!String.IsNullOrEmpty(value.ErrorCode)) readiness += "；手机状态码：" + value.ErrorCode;
        androidControlStatusText.Text = readiness;
        androidControlStatusText.Foreground = value.MqttEnabled && value.MqttConnected && value.NotificationAccessGranted && value.ListenerBound
            ? foreground : warning;
    }

    internal async Task RefreshDiagnosticsContextAsync()
    {
        // Only observes the active authenticated binding; never registers Toast,
        // requests a business toggle, or prepares a different device.
        var connection=publicBus.Connection;
        var active=await ((IMqttNotificationControl)this).GetActiveBoundDeviceAsync();
        if (disposed || Parent is null) return;
        await RefreshDevicesAsync(ReferenceEquals(connection,publicBus.Connection) ? active : null);
    }

    private Task RefreshDevicesAsync((Guid DeviceId,string Transport)? authenticated = null)
    {
        if (disposed || busy) return Task.CompletedTask;
        refreshDevicesButton.IsEnabled = false;
        try
        {
            var profiles = portMappings.GetDeviceProfiles().ToDictionary(profile => profile.DeviceId);
            var bound = portMappings.GetBoundDevices().GroupBy(device => device.DeviceId)
                .ToDictionary(group => group.Key, group => group.Count() == 1 ? group.Single().Transport : null);
            var choices = profiles.Values
                .Select(profile => new DeviceChoice { DeviceId = profile.DeviceId, Transport = bound.TryGetValue(profile.DeviceId, out string transport) ? transport : null, Name = profile.Name })
                .OrderBy(choice => choice.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(choice => choice.Transport, StringComparer.Ordinal)
                .ToArray();
            var previouslySelected = devicePicker.SelectedItem as DeviceChoice;
            refreshingNotificationDeviceChoices = true;
            try
            {
                devicePicker.Items.Clear();
                foreach (var choice in choices) devicePicker.Items.Add(choice);
                var verified = authenticated is { } target && publicBus.IsConnectedForDevice(target.DeviceId) &&
                    StringComparer.Ordinal.Equals(publicBus.Transport,target.Transport)
                    ? choices.SingleOrDefault(choice => choice.DeviceId == target.DeviceId &&
                        StringComparer.Ordinal.Equals(choice.Transport,target.Transport))
                    : null;
                if (verified != null && authenticated is { } exact &&
                    notificationLaunchConsent.SelectAuthenticated(exact.DeviceId,exact.Transport,verified.DeviceId,verified.Transport))
                    devicePicker.SelectedItem = verified;
                else if (previouslySelected is not null)
                    devicePicker.SelectedItem = choices.FirstOrDefault(choice => choice.DeviceId == previouslySelected.DeviceId && choice.Transport == previouslySelected.Transport);
                if (devicePicker.SelectedIndex < 0 && choices.Length == 1) devicePicker.SelectedIndex = 0;
            }
            finally
            {
                refreshingNotificationDeviceChoices = false;
                RefreshNotificationLaunchPreference();
                UpdateButtons();
            }
            credentialStatus.Text = choices.Length == 0
                ? "没有已登记的 #15 设备身份。"
                : choices.Any(choice => String.IsNullOrWhiteSpace(choice.Transport))
                    ? "已登记身份可选；当前会话尚未通过 transport_id 确认的设备需在开发者选项中绑定。"
                    : "选择目标设备；启用时核验认证账号和共享 MQTT 状态。";
            credentialStatus.Foreground = choices.Length == 0 || choices.Any(choice => String.IsNullOrWhiteSpace(choice.Transport)) ? warning : muted;
            UpdateButtons();
        }
        catch (Exception error)
        {
            credentialStatus.Text = "设备刷新失败；未启动 ADB 服务或修改映射。";
            credentialStatus.Foreground = warning;
            brokerStatus.Text = "已确认设备身份读取失败：" + error.GetBaseException().Message;
            brokerStatus.Foreground = warning;
        }
        finally
        {
            refreshDevicesButton.IsEnabled = !disposed && !busy;
        }
        return Task.CompletedTask;
    }

    private bool PrepareCredentials() => devicePicker.SelectedItem is DeviceChoice selected && PrepareCredentials(selected.DeviceId);

    private bool PrepareCredentials(Guid deviceId)
    {
        if (disposed || busy || deviceId == Guid.Empty) return false;
        try
        {
            var snapshot = ProtectedMqttBusCredentialStore.GetOrCreateForDevice(deviceId);
            credentialStatus.Text = snapshot.HasDevice(deviceId)
                ? "凭据：WEA host 与选定设备的受保护合成账号均已准备（仅当前 Windows 用户）；未显示或记录密码。"
                : "凭据：账号未建立。";
            credentialStatus.Foreground = foreground;
            UpdateButtons();
            return snapshot.HasDevice(deviceId);
        }
        catch (Exception error)
        {
            credentialStatus.Text = "凭据准备失败；没有启动认证业务。";
            credentialStatus.Foreground = warning;
            businessStatus.Text = error.GetBaseException().Message;
            businessStatus.Foreground = warning;
        }
        UpdateButtons();
        return false;
    }

    private void CopySelectedDeviceId()
    {
        if (devicePicker.SelectedItem is not DeviceChoice selected) return;
        try
        {
            Clipboard.SetText(selected.DeviceId.ToString("D"));
            credentialStatus.Text = "已复制当前已确认设备的逻辑 GUID；该标识不是 MQTT 密码。";
            credentialStatus.Foreground = foreground;
        }
        catch (Exception error)
        {
            credentialStatus.Text = "复制设备 GUID 失败：" + error.GetBaseException().Message;
            credentialStatus.Foreground = warning;
        }
    }

    private bool CopyAndroidPairingConfig() => devicePicker.SelectedItem is DeviceChoice selected && CopyAndroidPairingConfig(selected.DeviceId);

    private bool CopyAndroidPairingConfig(Guid deviceId)
    {
        if (disposed || busy || deviceId == Guid.Empty) return false;
        try
        {
            var snapshot = ProtectedMqttBusCredentialStore.ReadRequired(deviceId);
            var device = snapshot.CreateDeviceClient(deviceId);
            string payload = MqttPairingPayload.Serialize(portMappings.GetMqttBrokerPort(), deviceId, device.UserName, device.Password);
            Clipboard.SetText(payload);
            pairingClipboardTimer?.Stop();
            pairingClipboardText = payload;
            pairingClipboardTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
            pairingClipboardTimer.Tick += (_, _) =>
            {
                pairingClipboardTimer?.Stop();
                try
                {
                    if (pairingClipboardText != null && Clipboard.ContainsText() &&
                        StringComparer.Ordinal.Equals(Clipboard.GetText(), pairingClipboardText))
                        Clipboard.Clear();
                }
                catch { }
                pairingClipboardText = null;
            };
            pairingClipboardTimer.Start();
            credentialStatus.Text = "已复制当前设备的合成配对配置；请在 Android 伴侣显式粘贴，60 秒后按条件清除。";
            credentialStatus.Foreground = foreground;
            return true;
        }
        catch (Exception error)
        {
            credentialStatus.Text = "复制失败；请先准备合成凭据，并检查共享 MQTT 端口配置。";
            credentialStatus.Foreground = warning;
            businessStatus.Text = error.GetBaseException().Message;
            businessStatus.Foreground = warning;
        }
        return false;
    }

    private async Task<string> PreparePairingForUserAsync(Guid deviceId)
    {
        var selected = await SelectUserDeviceAsync(deviceId);
        var discovered = await Task.Run(() => AdbHostDiscovery.DiscoverRunningServer(3000));
        if (!portMappings.TryResolveCurrentTransport(deviceId, discovered, out var current) || !StringComparer.Ordinal.Equals(current, selected.Transport))
            throw new InvalidOperationException("设备连接尚未确认或已变化；请先返回登记并确认当前连接。");
        if (!PrepareCredentials(deviceId)) throw new InvalidOperationException("配对准备失败；没有启动通知桥，请检查设备身份后重试。");
        var client = ProtectedMqttBusCredentialStore.ReadRequired(deviceId).CreateDeviceClient(deviceId);
        return MqttPairingPayload.Serialize(portMappings.GetMqttBrokerPort(), deviceId, client.UserName, client.Password);
    }

    private async Task StartAsync()
    {

        if ((syntheticOnly.IsChecked != true && allowRealNotifications.IsChecked != true) || disposed || busy || HasActiveResources || devicePicker.SelectedItem is not DeviceChoice selected) return;
        notificationOwnership.RequireSelection(selected.DeviceId, notificationOwnership.Owner != Guid.Empty);
        currentUserDeviceId = selected.DeviceId;
        try
        {
            if (allowRealNotifications.IsChecked == true && !suppressRealNotificationConfirmation)
            {
                var realAnswer = MessageBox.Show(Window.GetWindow(this),
                    "本次允许所选且已认证的 Android 设备转发真实通知；手机端的通知转发开关仍须单独开启。标题和正文会交给 Windows Toast；按系统通知设置，Windows 可能在横幅、通知中心或锁屏显示并保留通知。WEA 不写入应用日志或持久文件，不代表 Windows 不会缓存或显示。WEA 正常停止时会清理本组 Toast 历史，但不能撤回已显示内容。\n\n联调请只使用固定、非敏感测试通知；请确认该设备为获准的隔离测试设备。是否继续？",
                    "允许真实通知联调", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (realAnswer != MessageBoxResult.Yes) return;
            }
            EnsureToastRegistrationForEnable();
        }
        catch (Exception error)
        {
            toastRegistrationStatus.Text = "Toast 身份准备失败；认证通知桥未启动。";
            toastRegistrationStatus.Foreground = warning;
            brokerStatus.Text = "认证通知桥未启动；" + error.GetBaseException().Message;
            brokerStatus.Foreground = warning;
            return;
        }
        busy = true;
        UpdateButtons();
        brokerStatus.Text = "认证通知业务：准备接入 MainWindow 持有的共享 MQTT 会话…";
        brokerStatus.Foreground = muted;
        await lifecycleGate.WaitAsync();
        try
        {
            await publicBus.EnsureStartedAsync(selected.DeviceId, selected.Transport);
            if (!publicBus.IsConnectedForDevice(selected.DeviceId)) throw new InvalidOperationException("共享 MQTT 会话未对选定设备完成认证连接。");
            credentialStatus.Text = "凭据：WEA host 与选定设备账号已由共享会话读取；未显示或记录密码。";
            credentialStatus.Foreground = foreground;

            int port = publicBus.Broker?.Port ?? portMappings.GetMqttBrokerPort();
            brokerStatus.Text = $"Broker：认证模式监听中\nIPv4 127.0.0.1:{port}\nIPv6 ::1:{port}\n匿名客户端及未配置身份默认拒绝";
            brokerStatus.Foreground = foreground;

            var service = publicBus.Connection;
            connectionStatus.Text = "MQTT Connected：WEA 使用受保护 host 凭据认证成功。";
            connectionStatus.Foreground = foreground;

            bool acceptRealNotifications = allowRealNotifications.IsChecked == true;
            if (acceptRealNotifications)
            {
                androidControlStatus = await RequestAndroidControlAsync(selected.DeviceId, MqttNotificationControlProtocol.Action.Status);
                UpdateAndroidControlStatus(androidControlStatus);
                if (!androidControlStatus.MqttEnabled || !androidControlStatus.MqttConnected)
                    throw new InvalidOperationException("Android MQTT 会话未连接；请先在手机端启用已配对的公共总线。");
                if (!androidControlStatus.NotificationAccessGranted)
                    throw new InvalidOperationException("Android 通知访问尚未授权；请在手机系统设置中授权 WEA 后重试。");
                if (!androidControlStatus.ListenerBound)
                    throw new InvalidOperationException("Android 通知监听尚未绑定；等待手机系统完成监听绑定后重试。");
            }

            await EnsureNotificationSubscriptionAsync(selected, acceptRealNotifications);
            if (acceptRealNotifications)
            {
                await EnablePhoneForwardingAsync(selected.DeviceId);
            }
            subscriptionStatus.Text = "订阅就绪：Broker 已实际观察到选定设备 notifications Topic 与 WEA response Topic。";
            subscriptionStatus.Foreground = foreground;
            businessStatus.Text = acceptRealNotifications
                ? "业务执行：两端通知订阅已就绪；等待该设备通知。通知内容不会写入日志。"
                : "业务执行：等待固定合成通知；真实通知会被拒绝。";
            businessStatus.Foreground = muted;
            refreshTimer.Start();
        }
        catch (Exception error)
        {
            var cleanup = unknownControlOutcome ? new List<Exception>() : await StopNotificationModuleAfterFailureAsync();
            brokerStatus.Text = "通知业务启动未完成；共享 MQTT 会话保留供其他模块重用。\n" + error.GetBaseException().Message +
                (cleanup.Count == 0 ? String.Empty : "\n订阅清理错误：" + String.Join(Environment.NewLine, cleanup.Select(item => item.GetBaseException().Message)));
            brokerStatus.Foreground = warning;
            connectionStatus.Text = publicBus.IsConnectedForDevice(selected.DeviceId)
                ? "MQTT Connected：WEA 仍已认证连接；通知启动步骤未完成。"
                : "MQTT Connected：WEA 认证连接未就绪。";
            connectionStatus.Foreground = publicBus.IsConnectedForDevice(selected.DeviceId) ? foreground : warning;
            subscriptionStatus.Text = "订阅就绪：否。";
            subscriptionStatus.Foreground = warning;
            businessStatus.Text = "业务执行：尚无通知处理。";
            businessStatus.Foreground = muted;
        }
        finally
        {
            busy = false;
            lifecycleGate.Release();
            UpdateButtons();
        }
    }

    private async Task EnablePhoneForwardingAsync(Guid deviceId, Func<bool> stillCurrent = null, Action onSend = null, string expectedEpoch = null)
    {
        androidControlStatus = await RequestAndroidControlAsync(deviceId, MqttNotificationControlProtocol.Action.Enable, stillCurrent, () =>
        {
            remoteForwardingMayBeEnabled = true;
            onSend?.Invoke();
        }, expectedEpoch);
        remoteForwardingEnabled = androidControlStatus.ForwardingEnabled;
        UpdateAndroidControlStatus(androidControlStatus);
        MqttNotificationControlProtocol.EnsureEnabled(androidControlStatus);
    }

    private void EnsureToastRegistrationForEnable()
    {
        if (WindowsToastAppRegistration.IsCurrentUserRegistered())
        {
            toastRegistrationStatus.Text = "Toast 身份：当前 WEA.exe 已注册。";
            toastRegistrationStatus.Foreground = foreground;
            return;
        }

        bool created = WindowsToastAppRegistration.RegisterCurrentUser();
        toastRegistrationStatus.Text = created ? "Toast 身份：已为当前用户配置 WEA 快捷方式。" : "Toast 身份：当前 WEA.exe 已注册。";
        toastRegistrationStatus.Foreground = foreground;
    }

    private async Task EnsureNotificationSubscriptionAsync(DeviceChoice selected, bool acceptRealNotifications)
    {
        if (notificationSubscribed) { notificationOwnership.RequireSelection(selected.DeviceId, true); return; }
        notificationOwnership.Claim(selected.DeviceId);
        var service = publicBus.Connection ?? throw new InvalidOperationException("WEA 认证 MQTT 客户端尚未连接。");
        toastSink ??= new WindowsToastNotificationSink(selected.DeviceId, OnToastActivated, appearanceStore: appearanceStore);
        toastSink.PresentationDiagnosticChanged -= OnToastPresentationDiagnostic;
        toastSink.PresentationDiagnosticChanged += OnToastPresentationDiagnostic;
        toastSink.ActivationDiagnosticChanged -= OnToastActivationDiagnostic;
        toastSink.ActivationDiagnosticChanged += OnToastActivationDiagnostic;
        string topic = $"wea/devices/{selected.DeviceId:D}/notifications";
        var handler = new MqttNotificationHandler(selected.DeviceId, toastSink, acceptRealNotifications, ChannelFilter);
        await publicBus.SubscribeAsync(NotificationOwnerId, selected.DeviceId, topic,
            async (message, token) => await HandleNotificationAsync(message, handler, service, selected.DeviceId, token));
        notificationSubscribed = true;
        realNotificationSubscription = acceptRealNotifications;
        await WaitForBrokerSubscriptionsAsync(publicBus.Broker, service.ClientId,
            new[] { topic, RequiredHostReplySubscription }, TimeSpan.FromSeconds(10));
        subscriptionStatus.Text = "订阅就绪：Broker 已实际观察到所选设备 notifications Topic 与 WEA response Topic。";
        subscriptionStatus.Foreground = foreground;
    }

    private async Task<MqttNotificationControlProtocol.Status> QueryAndroidStatusAsync(Guid deviceId) =>
        await RequestAndroidControlAsync(deviceId, MqttNotificationControlProtocol.Action.Status);

    private async Task HandleNotificationAsync(MqttBusMessage message, MqttNotificationHandler handler, MqttBusinessBusConnection service, Guid deviceId, CancellationToken token)
    {
        string correlation = Guid.TryParse(message.MessageId, out var messageGuid) ? "messageId=" + messageGuid.ToString("D") : "messageId=不可用";
        MqttNotificationResult result;
        try { result = await handler.ProcessAsync(message, token); }
        catch (TimeoutException) { UpdateBusinessStatus("业务执行：消息已过期；未确认投递。" + correlation, true); throw; }
        catch (UnauthorizedAccessException) { UpdateBusinessStatus("业务执行：来源身份不匹配；未确认投递。" + correlation, true); throw; }
        if (result.Result == NotificationResult.Rejected || result.Event is null)
        {
            string stage = result.RejectionStage == "classification" ? "分类拒绝" : result.RejectionStage == "parse" ? "解析拒绝" : "消息拒绝（可能已过期）";
            UpdateBusinessStatus("业务执行：" + stage + "；未确认投递。" + correlation, true);
            return;
        }
        string eventId = result.Event.EventId.ToString("D");
        if (result.Filtered)
        {
            message.ThrowIfExpired();
            var filteredAck = JsonSerializer.SerializeToUtf8Bytes(new { type = "notification-ack", eventId, result = "user-filtered" });
            await service.PublishWithExpiryAsync($"wea/devices/{deviceId:D}/commands", filteredAck, TimeSpan.FromSeconds(30), cancellationToken: token);
            UpdateBusinessStatus("通知已按黑名单屏蔽，未提交 Toast。", false);
            return;
        }
        if (result.Result == NotificationResult.Retry)
        {
            UpdateBusinessStatus("业务执行：Toast 投递失败或结果未确认；可能已尝试 Show，未发送业务成功回执。eventId=" + eventId + "；" + correlation, true);
            return;
        }
        UpdateBusinessStatus((result.Duplicate ? "业务执行：重复事件；本次未再次调用 Show。" : "业务执行：Windows Toast API Show 已返回；横幅与点击尚未确认。") + "eventId=" + eventId + "；业务回执准备发送。", false);
        message.ThrowIfExpired();
        var ack = JsonSerializer.SerializeToUtf8Bytes(new { type = "notification-ack", eventId, result = "toast-submitted" });
        try { await service.PublishWithExpiryAsync($"wea/devices/{deviceId:D}/commands", ack, TimeSpan.FromSeconds(30), cancellationToken: token); }
        catch { UpdateBusinessStatus("业务执行：回执发送失败；eventId=" + eventId + "；" + correlation, true); throw; }
        UpdateBusinessStatus((result.Duplicate ? "重复事件：本次未再次调用 Show。" : "Toast API Show 已返回；横幅与点击尚未确认。") + "eventId=" + eventId + "；" + correlation + "；业务回执已进入本地发送队列，尚未确认 Android 收到。\n" + (toastSink?.PresentationDiagnostic ?? "Toast sink 已释放。"), false);
    }

    private void OnToastActivated(ToastActivationRequest activation)
    {
        if (!notificationLaunchConsent.IsSelected(activation.DeviceId))
        {
            RecordActivation(activation.EventId, "拒绝：当前设备选择不匹配", DateTimeOffset.UtcNow, false, true);
            return;
        }
        RecordActivation(activation.EventId, "正在复核目标应用", DateTimeOffset.UtcNow, false, false);
        // Leave the WEA window and focus alone; the validated source app opens separately.
        _ = Task.Run(() => LaunchActivatedApplicationAsync(activation));
    }

    private async Task LaunchActivatedApplicationAsync(ToastActivationRequest activation)
    {
        string failureStage = "请确认当前设备的通知连接仍有效。";
        await lifecycleGate.WaitAsync();
        try
        {
            EnsureActivationCurrent(activation);
            if (disposed || !publicBus.IsConnectedForDevice(activation.DeviceId))
                throw new InvalidOperationException("认证通知业务模块已停止或 WEA MQTT 客户端未连接。");
#if !WEA_Z2R_TEST
            if (!notificationLaunchConsent.Allows(activation.DeviceId))
                throw new NotSupportedException("请先在通知桥诊断页允许本次研发验收的通知点击启动。");
#endif

            failureStage = "未能核对手机当前 USB/ADB 绑定。";
            var launchConnection = publicBus.Connection;
            var discovered = await Task.Run(() => AdbHostDiscovery.DiscoverRunningServer(3000));
            if (!portMappings.TryResolveCurrentTransport(activation.DeviceId, discovered, out string transport) ||
                !StringComparer.Ordinal.Equals(publicBus.Transport, transport) || launchConnection == null)
                throw new InvalidOperationException("通知来源设备的当前 transport_id 与 #15 已确认绑定不匹配；未启动应用。");

            failureStage = "未能确认来源应用仍可启动。";
            var metadata = await publicBus.GetAsync(activation.DeviceId, new[] { activation.Package }, CancellationToken.None);
            if (metadata is null || !metadata.TryGetValue(activation.Package, out var application) || application is null || application.HasLauncher != true)
                throw new InvalidOperationException("目标包未由认证 MQTT #2 应用清单确认可启动；未启动应用。");

            EnsureActivationCurrent(activation);
            RecordActivation(activation.EventId, "目标已核对，正在解析启动请求", DateTimeOffset.UtcNow, false, false);
            failureStage = "启动请求失败，请确认验收包完整解压且手机仍已连接。";
            var appearance = AppEntry.Map(new List<string> { activation.Package }, metadata).Single();
            var matches = discovered.Where(d => d.State == "device" && StringComparer.Ordinal.Equals(d.Transport, transport)).ToArray();
            if (matches.Length != 1 || string.IsNullOrWhiteSpace(matches[0].TransportId))
                throw new InvalidOperationException("未确认通知来源设备的当前连接。");
            var epoch = matches[0].TransportId;
            bool forwardAudio = notificationWindowPreferences.ShouldForwardAudio(activation.DeviceId, activation.Package);
            var command = LaunchCommand.ForAppWindow(transport, activation.Package, appearance.Label, forwardAudio);
            bool IsLiveNavigationTarget()
            {
                if (disposed || !notificationLaunchConsent.IsSelected(activation.DeviceId) ||
                    !publicBus.IsConnectedForDevice(activation.DeviceId) ||
                    !ReferenceEquals(launchConnection, publicBus.Connection) ||
                    !StringComparer.Ordinal.Equals(publicBus.Transport, transport))
                    return false;
                var current = AdbHostDiscovery.DiscoverRunningServer(3000);
                return portMappings.TryResolveCurrentTransport(activation.DeviceId, current, out var confirmed) &&
                       StringComparer.Ordinal.Equals(confirmed, transport) &&
                       current.Count(d => d.State == "device" &&
                           StringComparer.Ordinal.Equals(d.Transport, transport) &&
                           StringComparer.Ordinal.Equals(d.TransportId, epoch)) == 1;
            }
            try
            {
                if (notificationWindowPreferences.IsAdaptive(activation.DeviceId, activation.Package) && IsLiveNavigationTarget())
                {
                    var area = Dispatcher.Invoke(() => SystemParameters.WorkArea);
                    var metrics = AdbHostDiscovery.ReadMainDisplayMetrics(epoch);
                    command = LaunchCommand.ForAdaptiveAppWindow(transport, activation.Package, appearance.Label, metrics,
                        (int)area.Width - 64, (int)area.Height - 96, forwardAudio);
                }
            }
            catch (Exception error) when (error is IOException or TimeoutException or InvalidOperationException or ArgumentException or
                                           UnauthorizedAccessException or System.Net.Sockets.SocketException or System.Text.Json.JsonException)
            {
                // A missing preference or display metric does not waive the final target check.
            }
            bool StillAuthorizedAtProcessStart()
            {
                EnsureActivationCurrent(activation);
#if !WEA_Z2R_TEST
                if (!notificationLaunchConsent.Allows(activation.DeviceId)) return false;
#endif
                if (!IsLiveNavigationTarget()) return false;
                EnsureActivationCurrent(activation);
                return notificationLaunchConsent.IsSelected(activation.DeviceId) && notificationLaunchConsent.Allows(activation.DeviceId);
            }
            RecordActivation(activation.EventId, "启动请求已进入执行门禁", DateTimeOffset.UtcNow, false, false);
#if WEA_Z2R_TEST
            Wea.Fluent.ApplicationLaunch.Start(command, StillAuthorizedAtProcessStart);
#else
            Wea.Fluent.ApplicationLaunch.StartShortcut(command, StillAuthorizedAtProcessStart, appearance.IconPng,
                canNavigate: IsLiveNavigationTarget, transportEpoch: epoch,
                opened: child => MainWindow.ObserveNotificationScreenWindow(activation.DeviceId, transport, epoch, launchConnection, child),
                placementDeviceId: activation.DeviceId);
#endif
            RecordActivation(activation.EventId, "启动请求已发出；窗口待人工确认", DateTimeOffset.UtcNow, false, false);
        }
        catch (Exception error)
        {
            var reason = error.GetBaseException() switch
            {
                NotSupportedException => "请在通知桥接诊断中为当前设备开启「点击通知启动来源应用」。",
                TimeoutException => "通知已过期或连接已变化，请用一条新通知再试。",
                _ => failureStage,
            };
            RecordActivation(activation.EventId, "启动失败：" + reason, DateTimeOffset.UtcNow, false, true);
            UpdateBusinessStatus("未能打开来源应用：" + reason, true);
        }
        finally { lifecycleGate.Release(); }
    }

    private static void EnsureActivationCurrent(ToastActivationRequest activation)
    {
        if (Stopwatch.GetTimestamp() > activation.TokenDeadline)
            throw new TimeoutException("Toast 点击令牌已过期；未启动应用。");
        if (activation.MessageExpiresAtUtc <= DateTimeOffset.UtcNow)
            throw new TimeoutException("合成通知消息已过期；未启动应用。");
    }

    private void SetActivationStatus(string message, bool failed)
    {
        if (Dispatcher.CheckAccess())
        {
            activationStatus.Text = message;
            activationStatus.Foreground = failed ? warning : foreground;
        }
        else Dispatcher.BeginInvoke(new Action(() => SetActivationStatus(message, failed)));
    }

    private void UpdateBusinessStatus(string message, bool failed)
    {
        if (Dispatcher.CheckAccess())
        {
            businessStatus.Text = message;
            businessStatus.Foreground = failed ? warning : foreground;
        }
        else Dispatcher.BeginInvoke(new Action(() => UpdateBusinessStatus(message, failed)));
    }

    private void OnToastPresentationDiagnostic(string diagnostic) =>
        UpdateBusinessStatus("Toast 呈现诊断（不含通知正文）：" + diagnostic, false);

    private void OnToastActivationDiagnostic(Guid eventId, string stage, DateTimeOffset at, bool begin) =>
        RecordActivation(eventId, stage, at, begin, false);

    private void RecordActivation(Guid eventId, string stage, DateTimeOffset at, bool begin, bool failed)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(new Action(() => RecordActivation(eventId, stage, at, begin, failed))); return; }
        if (begin) activationTimeline.Begin(eventId, at);
        else if (!activationTimeline.Add(eventId, at, stage)) return;
        activationStatus.Text = activationTimeline.Render();
        activationStatus.Foreground = failed ? warning : foreground;
    }

    private static async Task WaitForBrokerSubscriptionsAsync(LoopbackMqttBrokerHost currentBroker, string clientId, IReadOnlyCollection<string> required, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            var clients = await currentBroker.GetConnectedClientsAsync();
            var client = clients.SingleOrDefault(candidate => StringComparer.Ordinal.Equals(candidate.ClientId, clientId));
            if (client is not null && required.All(topic => client.SubscribedTopics.Contains(topic, StringComparer.Ordinal))) return;
            await Task.Delay(100);
        }
        throw new TimeoutException("Broker did not observe all exact authenticated notification business subscriptions.");
    }

    private async Task RefreshClientsAsync()
    {
        var currentBroker = publicBus.Broker;
        var service = publicBus.Connection;
        if (currentBroker is null || service is null)
        {
            if (Dispatcher.CheckAccess())
            {
                brokerStatus.Text = "Broker：已停止；未监听端口。";
                connectionStatus.Text = "MQTT Connected：否。";
                subscriptionStatus.Text = "通知订阅：否。";
            }
            return;
        }
        if (Interlocked.Exchange(ref refreshInFlight, 1) != 0) return;
        try
        {
            var clients = await currentBroker.GetConnectedClientsAsync();
            if (!Dispatcher.CheckAccess()) return;
            if (disposed || !ReferenceEquals(publicBus.Broker, currentBroker) || !ReferenceEquals(publicBus.Connection, service)) return;
            brokerStatus.Text = $"Broker：共享认证会话监听中\nIPv4 127.0.0.1:{currentBroker.Port}\nIPv6 ::1:{currentBroker.Port}";
            brokerStatus.Foreground = foreground;
            connectionStatus.Text = service.Status.State switch
            {
                MqttBusConnectionState.Connected => "MQTT Connected：WEA 已认证；" + (clients.Any(client => client.ClientId == WindowsClientId) ? "Android 认证客户端在线。" : "等待 Android 客户端。"),
                MqttBusConnectionState.Reconnecting => "MQTT Connected：WEA 正在重连。",
                MqttBusConnectionState.Connecting => "MQTT Connected：WEA 正在认证连接。",
                _ => "MQTT Connected：WEA 客户端已停止。"
            };
            connectionStatus.Foreground = service.Status.State == MqttBusConnectionState.Connected ? foreground : warning;
            Guid deviceId = publicBus.DeviceId;
            var host = clients.SingleOrDefault(client => StringComparer.Ordinal.Equals(client.ClientId, WindowsClientId));
            string notificationTopic = $"wea/devices/{deviceId:D}/notifications";
            bool hostReady = host is not null && host.SubscribedTopics.Contains(notificationTopic, StringComparer.Ordinal) && host.SubscribedTopics.Contains(RequiredHostReplySubscription, StringComparer.Ordinal);
            subscriptionStatus.Text = !notificationSubscribed
                ? "通知业务订阅：已停用；共享 MQTT 会话仍可供应用元数据等业务使用。"
                : hostReady ? "订阅就绪：WEA notifications 与 response Topic 已由 Broker 确认。" : "订阅就绪：WEA 正在恢复 notifications / response Topic。";
            subscriptionStatus.Foreground = !notificationSubscribed || hostReady ? foreground : warning;
            var android = clients.Where(client => client.ClientId != WindowsClientId).ToArray();
            if (service.Status.State == MqttBusConnectionState.Connected)
            {
                // Client presence reports CONNECT only; module SUBACK belongs to its business status.
                string phoneState = android.Length == 0 ? "等待 Android MQTT 客户端。" : "Android MQTT 客户端在线。";
                connectionStatus.Text = "MQTT Connected：WEA 已认证；" + phoneState;
            }
        }
        catch (Exception error)
        {
            if (Dispatcher.CheckAccess())
            {
                connectionStatus.Text = "MQTT 状态读取失败：" + error.GetBaseException().Message;
                connectionStatus.Foreground = warning;
            }
        }
        finally { Interlocked.Exchange(ref refreshInFlight, 0); }
    }

    private Guid SelectedDeviceId() => (devicePicker.SelectedItem as DeviceChoice)?.DeviceId ?? Guid.Empty;

    private async Task StopAsync()
    {
        if (disposed || busy || (!notificationSubscribed && !remoteForwardingEnabled && !remoteForwardingMayBeEnabled)) return;
        busy = true;
        UpdateButtons();
        await lifecycleGate.WaitAsync();
        try
        {
            var failures = await StopNotificationModuleCoreAsync();
#if WEA_Z2R_TEST
            if (failures.Count == 0) { try { await publicBus.StopAsync(); } catch (Exception error) { failures.Add(error); } }
#endif
            if (failures.Count == 0)
            {
                brokerStatus.Text = publicBus.HasActiveResources ? "Broker：共享会话仍在运行；仅通知业务已停用。" : "Broker：已停止；未监听端口。";
                brokerStatus.Foreground = foreground;
                subscriptionStatus.Text = "通知业务订阅：已停用；共享会话可供应用元数据等业务使用。";
                subscriptionStatus.Foreground = foreground;
                businessStatus.Text = "业务执行：通知模块已停止。";
#if WEA_Z2R_TEST
                brokerStatus.Text = "测试 Broker 和通知订阅已停止；专用测试 Reverse 映射保留，未删除。";
#endif
                businessStatus.Foreground = muted;
                if (!publicBus.HasActiveResources)
                {
                    connectionStatus.Text = "MQTT Connected：否。";
                    refreshTimer.Stop();
                }
            }
            else
            {
                brokerStatus.Text = "通知订阅注销失败；共享会话保留并可重试。\n" + String.Join(Environment.NewLine, failures.Select(error => error.GetBaseException().Message));
                brokerStatus.Foreground = warning;
            }
        }
        finally
        {
            busy = false;
            lifecycleGate.Release();
            UpdateButtons();
        }
    }

    private async Task StopPublicBusAsync()
    {
        if (disposed || busy || !publicBus.HasActiveResources) return;
        busy = true;
        UpdateButtons();
        await lifecycleGate.WaitAsync();
        try
        {
            var failures = notificationSubscribed || remoteForwardingEnabled || remoteForwardingMayBeEnabled
                ? await StopNotificationModuleCoreAsync()
                : new List<Exception>();
            if (failures.Count == 0)
            {
                try { await publicBus.StopAsync(); }
                catch (Exception error) { failures.Add(error); }
            }
            if (failures.Count == 0)
            {
                refreshTimer.Stop();
                brokerStatus.Text = "Broker：已停止；共享会话资源已释放。";
#if WEA_Z2R_TEST
                brokerStatus.Text = "测试 Broker 和通知订阅已停止；专用测试 Reverse 映射保留，未删除。";
#endif
                connectionStatus.Text = "MQTT Connected：否。";
                subscriptionStatus.Text = "通知订阅：否。";
                businessStatus.Text = "业务执行：通知模块已停止。";
                brokerStatus.Foreground = foreground;
            }
            else
            {
                brokerStatus.Text = "公共会话停止未完成；未确认释放的资源仍保留。\n" + String.Join(Environment.NewLine, failures.Select(error => error.GetBaseException().Message));
                brokerStatus.Foreground = warning;
            }
        }
        finally
        {
            busy = false;
            lifecycleGate.Release();
            UpdateButtons();
        }
    }

    private async Task<List<Exception>> StopNotificationModuleAfterFailureAsync()
    {
        return await StopNotificationModuleCoreAsync();
    }

    private async Task<List<Exception>> StopNotificationModuleCoreAsync(bool disablePhone = true, Func<bool> stillCurrent = null, string expectedEpoch = null)
    {
        var failures = new List<Exception>();

        if (disablePhone && (remoteForwardingEnabled || remoteForwardingMayBeEnabled))
        {
            try
            {
                var owner = notificationOwnership.RequireOwner();
                var stopped = await RequestAndroidControlAsync(owner, MqttNotificationControlProtocol.Action.Disable, stillCurrent, expectedEpoch: expectedEpoch);
                androidControlStatus = stopped;
                UpdateAndroidControlStatus(stopped);
                remoteForwardingEnabled = stopped.ForwardingEnabled;
                MqttNotificationControlProtocol.EnsureStopped(stopped);
                remoteForwardingMayBeEnabled = false;
            }
            catch (Exception error)
            {
                failures.Add(new InvalidOperationException("Android 通知转发停止状态未确认；保留 Windows 通知订阅以免丢失仍在发送的通知。", error));
                return failures;
            }
        }

        failures.AddRange(await publicBus.UnsubscribeOwnerAsync(NotificationOwnerId));
        if (failures.Count == 0) { notificationSubscribed = false; realNotificationSubscription = false; }
        if (failures.Count == 0)
        {
            toastSink?.Dispose();
            toastSink = null;
            notificationOwnership.Release();
            remoteForwardingEnabled = false;
            remoteForwardingMayBeEnabled = false;
        }
        return failures;
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
#if WEA_Z2R_TEST
        StopLocalSyntheticToast();
#endif
        disposed = true;
        refreshTimer.Stop();
        await lifecycleGate.WaitAsync();
        try
        {
#if WEA_Z2R_TEST
            var failures = await StopNotificationModuleCoreAsync();
#else
            // Exiting the desktop is not the same as the user disabling forwarding.
            var failures = await StopNotificationModuleCoreAsync(disablePhone: false);
#endif
            if (failures.Count > 0) throw new AggregateException("Notification subscription cleanup reported failures.", failures);
        }
        finally { lifecycleGate.Release(); }
    }

    private void RefreshNotificationLaunchPreference()
    {
        var id = SelectedDeviceId();
        notificationLaunchConsent.Select(id);
        refreshingNotificationLaunchPreference = true;
        try
        {
            allowNotificationLaunch.IsEnabled = id != Guid.Empty;
            allowNotificationLaunch.IsChecked = notificationLaunchConsent.Allows(id);
        }
        finally { refreshingNotificationLaunchPreference = false; }
    }

    private void UpdateNotificationLaunchConsentStatus()
    {
        var id = SelectedDeviceId();
        notificationLaunchConsentStatus.Text = id == Guid.Empty ? "通知直跳：尚未选定设备。"
            : notificationLaunchConsent.Allows(id) ? "通知直跳：已开启，仅在主动点击后打开来源 App。"
            : "通知直跳：该设备已关闭，不影响通知转发。";
    }

    private void UpdateButtons()
    {
        if (disposed) return;
        UpdateNotificationLaunchConsentStatus();
        bool hasDevice = devicePicker.SelectedItem is DeviceChoice;
        bool canEditToastRegistration = !busy && !notificationSubscribed;
#if WEA_Z2R_TEST
        canEditToastRegistration = canEditToastRegistration && !localDiagnosticPending && localDiagnosticToast is null;
#endif
        bool toastRegistered = false;
        try
        {
            toastRegistered = WindowsToastAppRegistration.IsCurrentUserRegistered();
            toastRegistrationStatus.Text = toastRegistered
                ? "Toast 注册：当前用户开始菜单已指向此 WEA.exe。"
                : "Toast 注册：未配置；启用通知桥时可确认创建当前用户快捷方式。";
            toastRegistrationStatus.Foreground = toastRegistered ? foreground : muted;
            registerToastButton.IsEnabled = canEditToastRegistration && !toastRegistered;
            unregisterToastButton.IsEnabled = canEditToastRegistration && toastRegistered;
        }
        catch (Exception error)
        {
            toastRegistrationStatus.Text = "Toast 注册冲突：" + error.GetBaseException().Message;
            toastRegistrationStatus.Foreground = warning;
            registerToastButton.IsEnabled = false;
            unregisterToastButton.IsEnabled = false;
        }
        prepareCredentialsButton.IsEnabled = hasDevice && !busy && !notificationSubscribed;
        copyDeviceIdButton.IsEnabled = hasDevice;
        copyPairingConfigButton.IsEnabled = hasDevice && !busy && !notificationSubscribed;
        devicePicker.IsEnabled = !busy && !notificationSubscribed;
        syntheticOnly.IsEnabled = !busy && !notificationSubscribed;
        allowRealNotifications.IsEnabled = !busy && !notificationSubscribed;
        startButton.IsEnabled = hasDevice && (syntheticOnly.IsChecked == true || allowRealNotifications.IsChecked == true) && !busy && !HasActiveResources;
        stopButton.IsEnabled = (notificationSubscribed || remoteForwardingEnabled || remoteForwardingMayBeEnabled) && !busy;
        stopPublicBusButton.IsEnabled = publicBus.HasActiveResources && !busy;
        refreshDevicesButton.IsEnabled = !busy && !notificationSubscribed;
    }

    private TextBlock Text(string value, double size, Brush color) => new() { Text = value, FontSize = size, Foreground = color, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private Button Button(string value) => new Wpf.Ui.Controls.Button { Content = value, Foreground = foreground, Background = (Brush)new BrushConverter().ConvertFromString("#34302D"), Padding = new Thickness(14, 9, 14, 9), Margin = new Thickness(0, 5, 8, 5), Cursor = System.Windows.Input.Cursors.Hand };
    private Border Card(UIElement child) => new() { Background = (Brush)new BrushConverter().ConvertFromString("#242424"), CornerRadius = new CornerRadius(14), Padding = new Thickness(18), Margin = new Thickness(0, 12, 0, 0), Child = child };
}
