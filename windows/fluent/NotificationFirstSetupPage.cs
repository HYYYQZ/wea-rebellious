using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Wea.App;

internal sealed class NotificationFirstSetupPage : StackPanel
{
    internal NotificationFirstSetupPage(Action select, Action identity, Action pairing, Action back, Brush foreground, Brush muted)
    {
        Add("1. 连接手机并选择当前在线连接。", "选择连接设备", select, foreground);
        Add("2. 登记设备身份并明确确认当前连接；已有身份可直接确认。", "登记或确认设备身份", identity, foreground);
        Add("3. 为已确认设备准备配对配置；当前需在手机伴侣手动填写并保存。", "准备手机配对", pairing, foreground);
        Children.Add(new TextBlock { Text = "4. 在手机系统中授权 WEA 通知访问；未配对与未授权是两个独立步骤。完成后返回通知桥。", Foreground = muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
        var button = new Wpf.Ui.Controls.Button { Content = "返回通知桥接", Margin = new Thickness(0, 5, 8, 5), Padding = new Thickness(14, 9, 14, 9) };
        button.Click += (_, _) => back(); Children.Add(button);
    }
    private void Add(string description, string label, Action action, Brush foreground)
    {
        Children.Add(new TextBlock { Text = description, Foreground = foreground, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
        var button = new Wpf.Ui.Controls.Button { Content = label, Margin = new Thickness(0, 5, 8, 5), Padding = new Thickness(14, 9, 14, 9) };
        button.Click += (_, _) => action(); Children.Add(button);
    }
}
