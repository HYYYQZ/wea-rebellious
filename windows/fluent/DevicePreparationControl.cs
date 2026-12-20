using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace Wea.App;

internal sealed record DevicePreparationTarget(string Transport, string TransportId, string Label);
internal enum DevicePreparationOutcome { Canceled, NotReady, PairingPending, ManualStatusReceived, TestConfigSaved, TestAlreadyConfigured, PairingReceiptUnknown, FirstConfigSaved, FirstBusAuthenticated, FirstReceiptUnknown, FirstConfigRejected, DesktopConflict, AddDesktopSaved, AddDesktopReceiptUnknown }

// The product page and isolated fixture share this entry and target-change guard.
internal sealed class DevicePreparationControl : StackPanel
{
    private readonly Func<DevicePreparationTarget> selected;
    private readonly Func<DevicePreparationTarget, Task<DevicePreparationOutcome>> prepare;
    private readonly Button button = new() { Content = "确认并准备设备", Margin = new Thickness(0, 5, 0, 5), Padding = new Thickness(14, 9, 14, 9), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    internal DevicePreparationControl(Func<DevicePreparationTarget> selected, Func<DevicePreparationTarget, Task<DevicePreparationOutcome>> prepare, Brush foreground)
    {
        this.selected = selected; this.prepare = prepare;
        button.Foreground = foreground; status.Foreground = foreground;
        AutomationProperties.SetAutomationId(button, "devicePreparationStart");
        AutomationProperties.SetAutomationId(status, "devicePreparationStatus");
        button.Click += async (_, _) => await RunAsync();
        Children.Add(button); Children.Add(status);
    }
    private async Task RunAsync()
    {
        var target = selected();
        if (target is null || String.IsNullOrWhiteSpace(target.TransportId)) { status.Text = "请选择当前已授权设备。"; return; }
        button.IsEnabled = false; status.Text = "正在准备设备…";
        try {
            var result = await prepare(target);
            var current = selected();
            if (current is null || current.Transport != target.Transport || current.TransportId != target.TransportId) { status.Text = "手机连接已变化，请重新选择并确认；配对保留，通知不会自动开启。"; return; }
            status.Text = result switch {
                DevicePreparationOutcome.Canceled => "已取消；未开始准备。",
                DevicePreparationOutcome.AddDesktopSaved => "\u914D\u5BF9\u5DF2\u4FDD\u5B58\uff0c\u672A\u5207\u6362\u5F53\u524D\u4F1A\u8BDD\u3002",
                DevicePreparationOutcome.AddDesktopReceiptUnknown => "\u672A\u786E\u8BA4\u5B8C\u6210\uff0c\u53EF\u91CD\u8BD5\u300C\u6DFB\u52A0\u8FD9\u53F0\u7535\u8111\u300D\uff0c\u4E0D\u5FC5\u6E05\u9664\u624B\u673A\u914D\u7F6E\u3002",
                DevicePreparationOutcome.FirstConfigSaved => "\u624B\u673A\u5DF2\u4FDD\u5B58\u914D\u7F6E\uff0c\u5C1A\u672A\u9A8C\u8BC1 MQTT \u8FDE\u63A5\u3002",
                DevicePreparationOutcome.FirstBusAuthenticated => "\u624B\u673A\u5DF2\u4FDD\u5B58\u914D\u7F6E\uFF0C\u5E76\u901A\u8FC7 MQTT \u8BA4\u8BC1\u3002\u672A\u5F00\u542F\u901A\u77E5\u8F6C\u53D1\u3002",
                DevicePreparationOutcome.FirstReceiptUnknown => "\u672A\u6536\u5230\u4FDD\u5B58\u56DE\u6267\uff0c\u8BF7\u5148\u6838\u5BF9\u5DF2\u767B\u8BB0\u8BBE\u5907\uff1b\u4E0D\u4F1A\u81EA\u52A8\u91CD\u53D1\u3002",
                DevicePreparationOutcome.DesktopConflict => "\u624B\u673A\u4FDD\u7559\u4E86\u8FD9\u53F0\u7535\u8111\u7684\u65E7\u914D\u5BF9\u3002\u8BF7\u5728\u624B\u673A\u4E0A\u786E\u8BA4\u91CD\u65B0\u914D\u5BF9\uFF1B\u5176\u4ED6\u7535\u8111\u4E0D\u53D7\u5F71\u54CD\u3002",
                DevicePreparationOutcome.FirstConfigRejected => "\u624B\u673A\u62D2\u7EDD\u914D\u7F6E\uff0c\u672A\u5F00\u542F MQTT \u6216\u901A\u77E5\u8F6C\u53D1\u3002",
                DevicePreparationOutcome.TestAlreadyConfigured => "\u624B\u673A\u5DF2\u6709\u914D\u7F6E\uff0c\u672A\u91CD\u590D\u9996\u6B21\u8BBE\u7F6E\u3002",
                DevicePreparationOutcome.PairingReceiptUnknown => "\u6d4b\u8bd5\u914d\u7f6e\u53ef\u80fd\u5df2\u4fdd\u5b58\uff0c\u4f46\u672a\u6536\u5230\u56de\u6267\u3002",
                DevicePreparationOutcome.TestConfigSaved => "\u6D4B\u8BD5\u914D\u7F6E\u5DF2\u4FDD\u5B58\uff1b\u672A\u542F\u52A8 MQTT \u6216\u901A\u77E5\u3002",
                DevicePreparationOutcome.PairingPending => "首次配对尚未开放。",
                DevicePreparationOutcome.ManualStatusReceived => "收到已有档案的状态回复。",
                _ => "手机配对或连接尚未就绪，请查看上方状态。"
            };
        } catch (Exception) { status.Text = "设备准备未完成，请检查连接后重试。"; }
        finally { button.IsEnabled = true; }
    }
}
