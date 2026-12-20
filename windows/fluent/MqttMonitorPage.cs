using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Wea.MqttBus;

namespace Wea.App;

internal sealed class MqttMonitorPage : StackPanel, IDisposable
{
    private readonly Func<LoopbackMqttBrokerHost> getBroker;
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBox filter = new() { MinWidth = 180, Margin = new Thickness(4) };
    private readonly CheckBox pause = new() { Content = "暂停列表刷新", Margin = new Thickness(6) };
    private readonly ListView list = new() { MinHeight = 260, MaxHeight = 400 };
    private readonly TextBox detail = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MinHeight = 90, AcceptsReturn = true };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private MqttBusMonitor monitor;
    private LoopbackMqttBrokerHost broker;

    internal MqttMonitorPage(Func<LoopbackMqttBrokerHost> getBroker, Brush foreground)
    {
        this.getBroker = getBroker;
        Children.Add(new TextBlock { Text = "仅监视本进程已认证 Broker 的授权后发布；默认关闭。只保留白名单投影，不显示原始消息或真实通知正文。", Foreground = foreground, TextWrapping = TextWrapping.Wrap });
        var buttons = new WrapPanel();
        var start = new Button { Content = "开始监视", Margin = new Thickness(4) };
        var stop = new Button { Content = "停止监视", Margin = new Thickness(4) };
        var clear = new Button { Content = "清空", Margin = new Thickness(4) };
        var copy = new Button { Content = "复制选中投影", Margin = new Thickness(4) };
        System.Windows.Automation.AutomationProperties.SetAutomationId(start, "mqttMonitorStart");
        System.Windows.Automation.AutomationProperties.SetAutomationId(stop, "mqttMonitorStop");
        System.Windows.Automation.AutomationProperties.SetAutomationId(clear, "mqttMonitorClear");
        System.Windows.Automation.AutomationProperties.SetAutomationId(list, "mqttMonitorRows");
        System.Windows.Automation.AutomationProperties.SetAutomationId(filter, "mqttMonitorFilter");
        System.Windows.Automation.AutomationProperties.SetAutomationId(pause, "mqttMonitorPause");
        System.Windows.Automation.AutomationProperties.SetAutomationId(detail, "mqttMonitorDetail");
        start.Click += (_, _) => Start(); stop.Click += (_, _) => Stop(); clear.Click += (_, _) => { monitor?.Clear(); list.ItemsSource = null; detail.Clear(); };
        copy.Click += (_, _) => { if (list.SelectedItem is MqttMonitorRow row) try { Clipboard.SetText(row.Properties + Environment.NewLine + row.Projection); } catch (Exception) { status.Text = "复制失败。"; } };
        buttons.Children.Add(start); buttons.Children.Add(stop); buttons.Children.Add(clear); buttons.Children.Add(copy); buttons.Children.Add(pause); buttons.Children.Add(filter);
        Children.Add(buttons);
        status.Foreground = foreground; status.Text = "监视已停止；不会启动 Broker。"; Children.Add(status);
        var view = new GridView();
        foreach (var pair in new[] { ("时间", "Time"), ("阶段", "Stage"), ("来源", "Source"), ("Topic", "Topic"), ("类型", "Type"), ("QoS", "Qos"), ("长度", "Length") })
        {
            var binding = new System.Windows.Data.Binding(pair.Item2);
            if (pair.Item2 == "Time") binding.StringFormat = "{0:HH:mm:ss.fff}";
            view.Columns.Add(new GridViewColumn { Header = pair.Item1, DisplayMemberBinding = binding });
        }
        list.View = view; list.SelectionChanged += (_, _) => { if (list.SelectedItem is MqttMonitorRow row) detail.Text = row.Properties + Environment.NewLine + row.Projection; else detail.Clear(); };
        Children.Add(list); Children.Add(detail);
        timer.Tick += (_, _) => Refresh(); Unloaded += (_, _) => Dispose();
    }
    private void Start()
    {
        if (monitor is not null) return;
        var current = getBroker();
        if (current is null || !current.IsRunning) { status.Text = "认证 Broker 未运行；未启动或修改会话。"; return; }
        var candidate = new MqttBusMonitor();
        if (!current.AttachMonitor(candidate)) { candidate.Dispose(); status.Text = "无法附加：Broker 非认证模式或已有监视器。"; return; }
        broker = current; monitor = candidate; timer.Start(); status.Text = "监视中；未知内容及真实通知正文始终隐藏。";
    }
    private void Refresh()
    {
        if (monitor is null) return;
        if (broker is null || !broker.IsRunning || !ReferenceEquals(broker, getBroker())) { Stop(); status.Text = "Broker 已停止或变化，监视已停止。"; return; }
        status.Text = "监视中；未知内容及真实通知正文始终隐藏。队列丢弃：" + monitor.Dropped + "；历史最多 256 条。";
        if (pause.IsChecked == true) return;
        string query = filter.Text.Trim();
        var selected = list.SelectedItem as MqttMonitorRow;
        list.ItemsSource = monitor.Snapshot().Where(row => query.Length == 0 || row.Topic.Contains(query, StringComparison.OrdinalIgnoreCase) || row.Type.Contains(query, StringComparison.OrdinalIgnoreCase) || row.Source.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (selected is not null) list.SelectedItem = selected;
    }
    private void Stop()
    {
        timer.Stop(); var current = monitor; monitor = null;
        if (current is not null) { broker?.DetachMonitor(current); current.Dispose(); }
        broker = null; list.ItemsSource = null; detail.Clear(); status.Text = "监视已停止；内存记录已清除。";
    }
    public void Dispose() => Stop();
}
