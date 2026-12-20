using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Wea.App;

internal sealed class NotificationPairingSetupPage : StackPanel
{
    private sealed record Choice(Guid DeviceId, string Name, string Transport) { public override string ToString() => Name + " · 已确认连接"; }
    private readonly IMqttNotificationControl controller;
    private readonly Func<bool> confirm;
    private readonly ComboBox devices = new();
    private readonly Button prepare = new() { Content = "准备手机配对", Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(12) };
    private readonly Button copy = new() { Content = "复制完整配对配置", Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(12), IsEnabled = false };
    private DispatcherTimer clipboardTimer;
    private string clipboardValue;
    private readonly Button cancel = new() { Content = "返回首次设置", Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(12) };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock configuration = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
    internal bool IsBusy { get; private set; }
    internal NotificationPairingSetupPage(IMqttNotificationControl controller, Action back, Func<bool> confirm, Brush foreground)
    {
        this.controller = controller; this.confirm = confirm;
        Children.Add(new TextBlock { Text = "仅供开发诊断。自动配对交付尚未实现；剪贴板可能被系统或其他应用保留，不能作为安全交付路径。", Foreground = foreground, TextWrapping = TextWrapping.Wrap });
        AutomationProperties.SetAutomationId(devices, "firstPairingDevice");
        Children.Add(devices);
        foreach (var device in controller.GetUserDevices().Where(x => !String.IsNullOrWhiteSpace(x.Transport))) devices.Items.Add(new Choice(device.DeviceId, device.Name, device.Transport));
        devices.SelectionChanged += (_, _) => { configuration.Text = ""; copy.IsEnabled = false; prepare.IsEnabled = !IsBusy && devices.SelectedItem is Choice; };
        prepare.IsEnabled = false;
        AutomationProperties.SetAutomationId(prepare, "firstPairingPrepare");
        prepare.Click += async (_, _) => await PrepareAsync();
        Children.Add(prepare);
        copy.Click += (_, _) =>
        {
            if (String.IsNullOrWhiteSpace(configuration.Text)) return;
            try {
                clipboardValue = configuration.Text; Clipboard.SetText(clipboardValue);
                clipboardTimer?.Stop(); clipboardTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
                clipboardTimer.Tick += (_, _) => { clipboardTimer.Stop(); try { if (clipboardValue != null && Clipboard.ContainsText() && Clipboard.GetText() == clipboardValue) Clipboard.Clear(); } catch { } clipboardValue = null; };
                clipboardTimer.Start(); status.Text = "已复制诊断配置；剪贴板历史可能保留。安全跨设备交付尚未实现。";
            } catch { clipboardValue = null; status.Text = "复制失败；未更改手机配置。"; }
        };
        Children.Add(copy);
        status.Text = devices.Items.Count == 0 ? "没有已确认连接的设备；请返回并登记或确认当前连接。" : "请选择设备，再确认准备配对配置。";
        status.Foreground = foreground; AutomationProperties.SetAutomationId(status, "firstPairingStatus"); Children.Add(status);
        configuration.Foreground = foreground; Children.Add(configuration);
        Unloaded += (_, _) => configuration.Text = "";
        cancel.Click += (_, _) => { if (!IsBusy) back(); }; Children.Add(cancel);
    }
    private async Task PrepareAsync()
    {
        if (IsBusy || devices.SelectedItem is not Choice selected) return;
        if (!confirm()) { status.Text = "已取消；未准备配置，也未启用通知桥。"; return; }
        IsBusy = true; prepare.IsEnabled = false; devices.IsEnabled = false; cancel.IsEnabled = false;
        try { string value = await controller.PreparePairingAsync(selected.DeviceId); if (IsLoaded) { configuration.Text = value; copy.IsEnabled = true; status.Text = "仅供诊断；安全交付尚未实现，手机配对尚未验证。"; } }
        catch (Exception error) { status.Text = "准备未完成：" + error.Message; }
        finally { IsBusy = false; devices.IsEnabled = true; cancel.IsEnabled = true; prepare.IsEnabled = devices.SelectedItem is Choice; }
    }
}
