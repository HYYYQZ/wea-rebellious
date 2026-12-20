#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Wea.Notification;

namespace Wea.App;

internal sealed class NotificationChannelFilterPanel : StackPanel
{
    private readonly NotificationChannelFilter filter;
    private readonly ListBox recent = new() { MaxHeight = 240 };
    private readonly ListBox rules = new() { MaxHeight = 180 };
    private readonly TextBlock feedback = new() { TextWrapping = TextWrapping.Wrap };
    private Guid device;

    internal NotificationChannelFilterPanel(NotificationChannelFilter filter, Brush foreground, Brush muted)
    {
        this.filter = filter;
        Children.Add(new TextBlock { Text = "通知黑名单", FontSize = 18, Foreground = foreground });
        Children.Add(new TextBlock { Text = "最近 20 条（本次运行） · 仅显示应用、渠道和时间，不保存通知正文。右键记录可屏蔽该应用的当前渠道。",
            Foreground = muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6) });
        AutomationProperties.SetAutomationId(recent, "notificationRecentChannels");
        AutomationProperties.SetAutomationId(rules, "notificationBlockedChannels");
        Children.Add(recent);
        var refresh = new System.Windows.Controls.Button { Content = "刷新记录", HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 8, 0, 8) };
        refresh.Click += (_, _) => Refresh();
        Children.Add(refresh);
        Children.Add(new TextBlock { Text = "已屏蔽 · 右键撤销", Foreground = foreground });
        Children.Add(rules);
        feedback.Foreground = muted;
        Children.Add(feedback);
    }

    internal void SelectDevice(Guid value)
    {
        if (device != value) feedback.Text = "";
        device = value;
        Refresh();
    }

    internal void Refresh()
    {
        recent.Items.Clear();
        rules.Items.Clear();
        if (device == Guid.Empty)
        {
            recent.Items.Add("请先选择已登记的手机。");
            return;
        }
        if (filter.CouldNotLoadRules) feedback.Text = "黑名单文件无法读取，现有规则未被覆盖。";
        var blocked = filter.Rules(device);
        foreach (var entry in filter.Recent(device))
        {
            var key = entry.Key;
            string channel = key?.ChannelId ?? "旧版未提供渠道";
            var item = Row($"{entry.ReceivedAt.ToLocalTime():HH:mm:ss}  {entry.AppName}  ·  {channel}", entry.Package);
            if (key is not null && !blocked.Contains(key) && !filter.CouldNotLoadRules)
                SetMenu(item, "屏蔽此应用的此渠道", () => Apply(key, true));
            recent.Items.Add(item);
        }
        if (recent.Items.Count == 0) recent.Items.Add("暂无转发记录。");
        foreach (var key in blocked)
        {
            var item = Row(key.Package + "  ·  " + key.ChannelId, key.Package);
            SetMenu(item, "取消屏蔽", () => Apply(key, false));
            rules.Items.Add(item);
        }
        if (rules.Items.Count == 0) rules.Items.Add("暂无屏蔽规则。");
    }

    private static ListBoxItem Row(string label, string tip) =>
        new() { Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, ToolTip = tip };

    private static void SetMenu(ListBoxItem row, string caption, Action operation)
    {
        var menu = new ContextMenu();
        var action = new MenuItem { Header = caption };
        action.Click += (_, _) => operation();
        menu.Items.Add(action);
        row.ContextMenu = menu;
    }

    private void Apply(NotificationChannelKey key, bool blocked)
    {
        if (key.DeviceId != device) return;
        try
        {
            filter.SetBlocked(key, blocked);
            feedback.Text = blocked ? "已屏蔽。此应用的其他渠道不受影响。" : "已取消屏蔽。只恢复新通知。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            feedback.Text = "未能保存规则，原设置未改变。";
        }
        Refresh();
    }
}
