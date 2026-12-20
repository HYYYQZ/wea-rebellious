using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Linq;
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

namespace Wea.App;

internal sealed class MqttBusTestHostPage : UserControl, IAsyncDisposable
{
    private const string WindowsClientId = "wea-synthetic-service";
    private const string AndroidClientId = "wea-synthetic-android";
    private const string ResponseSubscription = "wea/bus/replies/wea-synthetic-service/+";
    private const string AndroidResponseSubscription = "wea/bus/replies/wea-synthetic-android/+";
    private static readonly string[] RequiredWindowsTopics =
    {
        "wea/synthetic/android/ready",
        "wea/synthetic/windows/echo",
        "wea/synthetic/android/restart"
    };
    private static readonly string[] RequiredWindowsSubscriptions = RequiredWindowsTopics.Concat(new[] { ResponseSubscription }).ToArray();
    private static readonly string[] RequiredAndroidSubscriptions = { AndroidResponseSubscription, "wea/synthetic/android/command" };
    private readonly PortMappingManager portMappings;
    private readonly Brush foreground;
    private readonly Brush muted;
    private readonly Brush warning;
    private readonly CheckBox syntheticMode = new();
    private readonly Button startButton;
    private readonly Button stopButton;
    private readonly Button restartButton;
    private readonly TextBlock brokerStatus;
    private readonly TextBlock connectionStatus;
    private readonly TextBlock windowsBusStatus;
    private readonly TextBlock clientStatus;
    private readonly TextBlock businessStatus;
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
    private readonly DispatcherTimer refreshTimer;
    private LoopbackMqttBrokerHost broker;
    private MqttBusinessBusConnection windowsBus;
    private MqttBrokerPortLease mqttPortLease;
    private bool disposed;
    private bool busy;
    private int refreshInFlight;
    private int jsonEchoes;
    private int binaryEchoes;

    public MqttBusTestHostPage(PortMappingManager portMappingManager, Brush foreground, Brush muted, Brush warning)
    {
        portMappings = portMappingManager ?? throw new ArgumentNullException(nameof(portMappingManager));
        this.foreground = foreground;
        this.muted = muted;
        this.warning = warning;

        var root = new StackPanel();
        var intro = new StackPanel();
        intro.Children.Add(Text("测试 Broker", 19, foreground));
        intro.Children.Add(Text("WEA.exe 内嵌 MQTTnet Broker。只有显式开启匿名合成模式并点击启动后才会监听。", 13, muted));
        root.Children.Add(Card(intro));

        var modeCard = new StackPanel();
        syntheticMode.Content = Text("我确认仅使用合成数据（匿名连接，无身份认证或 Topic ACL）", 13, foreground);
        syntheticMode.Foreground = foreground;
        AutomationProperties.SetName(syntheticMode, "启用匿名 MQTT 合成测试模式");
        AutomationProperties.SetAutomationId(syntheticMode, "mqttSyntheticModeConsent");
        syntheticMode.Checked += (_, _) => UpdateButtons();
        syntheticMode.Unchecked += (_, _) => UpdateButtons();
        modeCard.Children.Add(syntheticMode);
        modeCard.Children.Add(Text("不接入真实通知、凭据或生产数据。Broker 只绑定 IPv4 与 IPv6 回环地址。", 13, muted));
        var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        startButton = Button("启动测试 Broker");
        AutomationProperties.SetName(startButton, "启动匿名合成 MQTT 测试 Broker");
        AutomationProperties.SetAutomationId(startButton, "mqttBrokerStart");
        startButton.Click += async (_, _) => await StartBrokerAsync();
        stopButton = Button("停止并释放端口");
        AutomationProperties.SetName(stopButton, "停止 MQTT 测试 Broker 并释放端口");
        AutomationProperties.SetAutomationId(stopButton, "mqttBrokerStop");
        stopButton.IsEnabled = false;
        stopButton.Click += async (_, _) => await StopBrokerAsync();
        restartButton = Button("模拟 Broker 重启");
        AutomationProperties.SetName(restartButton, "模拟 Broker 重启并检查总线订阅恢复");
        AutomationProperties.SetAutomationId(restartButton, "mqttBrokerRestart");
        restartButton.Click += async (_, _) => await RestartBrokerFromUiAsync();
        actions.Children.Add(startButton);
        actions.Children.Add(stopButton);
        actions.Children.Add(restartButton);
        modeCard.Children.Add(actions);
        root.Children.Add(Card(modeCard));

        brokerStatus = Text("Broker：已停止；未监听任何端口。", 14, muted);
        connectionStatus = Text("MQTT Connected：暂无运行中的 Broker。", 14, muted);
        windowsBusStatus = Text("WEA MQTT 客户端：已停止。", 14, muted);
        clientStatus = Text("Broker 侧订阅观察：无。", 13, muted);
        businessStatus = Text("业务执行：等待合成 Android 请求。", 13, muted);
        var statusCard = new StackPanel();
        statusCard.Children.Add(Text("状态", 19, foreground));
        brokerStatus.Margin = new Thickness(0, 10, 0, 4);
        connectionStatus.Margin = new Thickness(0, 4, 0, 4);
        windowsBusStatus.Margin = new Thickness(0, 4, 0, 4);
        clientStatus.Margin = new Thickness(0, 4, 0, 4);
        businessStatus.Margin = new Thickness(0, 4, 0, 0);
        statusCard.Children.Add(brokerStatus);
        statusCard.Children.Add(connectionStatus);
        statusCard.Children.Add(windowsBusStatus);
        statusCard.Children.Add(clientStatus);
        statusCard.Children.Add(businessStatus);
        root.Children.Add(Card(statusCard));

        var explanation = new StackPanel();
        explanation.Children.Add(Text("状态含义", 17, foreground));
        explanation.Children.Add(Text("Connected 只表示 Broker 已接收客户端连接。订阅数来自 Broker 实际收到的 SUBSCRIBE；业务成功需要对端实际处理并返回对应响应，本页不会把连接或订阅当作业务成功。", 13, muted));
        explanation.Children.Add(Text("Android MQTT Reverse 固定使用设备本机端口 21883；Broker 使用 #15 MQTT Reverse 预置中的 Windows 端口。映射是否存在、Android 是否完成订阅及业务响应仍需分别验证。", 13, muted));
        root.Children.Add(Card(explanation));
        Content = root;

        refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        refreshTimer.Tick += (_, _) => _ = RefreshClientsAsync();
        UpdateButtons();
    }

    public bool HasActiveResources => broker is not null || windowsBus is not null || mqttPortLease is not null || busy;

    private async Task StartBrokerAsync()
    {
        if (syntheticMode.IsChecked != true || disposed || busy || HasActiveResources) return;
        busy = true;
        UpdateButtons();
        brokerStatus.Text = "Broker：正在启动并绑定回环端口…";
        brokerStatus.Foreground = muted;
        await lifecycleGate.WaitAsync();
        try
        {
            if (disposed) return;
            mqttPortLease = portMappings.AcquireMqttBrokerPortLease();
            int port = mqttPortLease.Port;
            var created = new LoopbackMqttBrokerHost(port);
            broker = created;
            await created.StartAsync();
            brokerStatus.Text = $"Broker：监听中\nIPv4 127.0.0.1:{port}\nIPv6 ::1:{port}\n匿名合成测试模式";
            brokerStatus.Foreground = foreground;
            var service = new MqttBusinessBusConnection(WindowsClientId, port, allowLegacySyntheticMessages: true);
            windowsBus = service;
            await service.StartAsync();
            await WaitForStateAsync(service, MqttBusConnectionState.Connected, TimeSpan.FromSeconds(10));
            await service.SubscribeAsync("wea/synthetic/android/ready", HandleAndroidReadyAsync);
            await service.SubscribeAsync("wea/synthetic/windows/echo", HandleWindowsEchoAsync);
            await service.SubscribeAsync("wea/synthetic/android/restart", HandleAndroidRestartAsync);
            await WaitForBrokerSubscriptionsAsync(created, service.ClientId, RequiredWindowsSubscriptions, TimeSpan.FromSeconds(10));
            connectionStatus.Text = "MQTT Connected：WEA 合成客户端已连接；等待 Android 客户端。";
            windowsBusStatus.Text = "WEA MQTT 客户端：Connected；Broker 已观察到 4 个订阅（含响应 Topic）。";
            clientStatus.Text = "Broker 侧订阅观察：等待 Android SUBSCRIBE。";
            businessStatus.Text = "业务执行：等待 Android ready、JSON / 二进制 echo 请求。";
            businessStatus.Foreground = muted;
            refreshTimer.Start();
        }
        catch (Exception ex)
        {
            var cleanupFailures = await DisposeEndpointsAfterStartFailureAsync();
            brokerStatus.Text = cleanupFailures.Count == 0
                ? "Broker：启动失败；WEA 未改写冲突端口。\n" + FormatFailures(new[] { ex })
                : "Broker：启动失败；清理未完成，资源仍保留且端口释放状态未知。\n" + FormatFailures(new[] { ex }.Concat(cleanupFailures));
            brokerStatus.Foreground = warning;
            connectionStatus.Text = cleanupFailures.Count == 0 ? "MQTT Connected：未连接。" : "MQTT Connected：清理未完成，连接状态未知。";
            windowsBusStatus.Text = cleanupFailures.Count == 0 ? "WEA MQTT 客户端：未连接或订阅未就绪。" : "WEA MQTT 客户端：清理未完成，状态未知。";
            clientStatus.Text = cleanupFailures.Count == 0 ? "Broker 侧订阅观察：无。" : "Broker 侧订阅观察：清理未完成，状态未知。";
            businessStatus.Text = cleanupFailures.Count == 0 ? "业务执行：无。" : "业务执行：清理未完成，状态未知。";
            businessStatus.Foreground = cleanupFailures.Count == 0 ? muted : warning;
        }
        finally
        {
            busy = false;
            lifecycleGate.Release();
            UpdateButtons();
        }
    }

    private async Task HandleAndroidReadyAsync(MqttBusMessage request, CancellationToken cancellationToken)
    {
        request.ThrowIfExpired();
        using (var json = JsonDocument.Parse(request.Payload))
        {
            if (!json.RootElement.TryGetProperty("ready", out var ready) || ready.ValueKind != JsonValueKind.True)
                throw new InvalidDataException("Unexpected synthetic Android ready request.");
        }
        var service = windowsBus;
        if (service is null) return;
        await service.ReplyAsync(request, Encoding.UTF8.GetBytes("{\"ready\":true}"), cancellationToken);
        UpdateBusinessStatus("Android → Windows：ready handler executed; correlated response published.", false);
    }

    private async Task HandleWindowsEchoAsync(MqttBusMessage request, CancellationToken cancellationToken)
    {
        request.ThrowIfExpired();
        bool jsonEcho = request.Payload.Length > 0 && request.Payload[0] == (byte)'{';
        if (jsonEcho)
        {
            using var json = JsonDocument.Parse(request.Payload);
            if (!json.RootElement.TryGetProperty("kind", out var kind) || kind.GetString() != "synthetic-json")
                throw new InvalidDataException("Unexpected synthetic JSON echo request.");
            Interlocked.Increment(ref jsonEchoes);
        }
        else if (request.Payload.SequenceEqual(new byte[] { 0x10, 0x20, 0x30, 0x40 }))
        {
            Interlocked.Increment(ref binaryEchoes);
        }
        else throw new InvalidDataException("Unexpected synthetic binary echo request.");

        var service = windowsBus;
        if (service is null) return;
        await service.ReplyAsync(request, request.Payload, cancellationToken);
        UpdateBusinessStatus(jsonEcho ? "Android → Windows：JSON echo handler completed and replied." : "Android → Windows：binary echo handler completed and replied.", false);

        int binaryCount = Volatile.Read(ref binaryEchoes);
        if (!jsonEcho && binaryCount > 0 && Volatile.Read(ref jsonEchoes) == binaryCount)
            _ = Task.Run(() => SendAndroidCommandAsync(service));
    }

    private async Task HandleAndroidRestartAsync(MqttBusMessage request, CancellationToken cancellationToken)
    {
        request.ThrowIfExpired();
        using (var json = JsonDocument.Parse(request.Payload))
        {
            if (!json.RootElement.TryGetProperty("restart", out var restart) || restart.ValueKind != JsonValueKind.True)
                throw new InvalidDataException("Unexpected synthetic Android restart request.");
        }
        var service = windowsBus;
        var currentBroker = broker;
        if (service is null || currentBroker is null) return;
        await service.ReplyAsync(request, Encoding.UTF8.GetBytes("{\"restart\":\"accepted\"}"), cancellationToken);
        UpdateBusinessStatus("Android → Windows：restart request accepted; reconnect verification is running.", false);
        _ = Task.Run(() => RestartBrokerAfterAndroidRequestAsync(currentBroker, service, request.ExpiresAtUtc!.Value));
    }

    private async Task SendAndroidCommandAsync(MqttBusinessBusConnection service)
    {
        try
        {
            var reply = await service.RequestAsync(
                "wea/synthetic/android/command",
                Encoding.UTF8.GetBytes("{\"kind\":\"synthetic-command\"}"),
                TimeSpan.FromSeconds(15));
            using var json = JsonDocument.Parse(reply.Payload);
            if (!json.RootElement.TryGetProperty("handler", out var handler) || handler.GetString() != "android" ||
                !json.RootElement.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
                throw new InvalidDataException("Android synthetic command reply did not match the expected response.");
            if (ReferenceEquals(windowsBus, service))
                UpdateBusinessStatus("Windows → Android：command was handled and a correlated response returned.", false);
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(windowsBus, service)) UpdateBusinessStatus("Windows → Android：synthetic command failed: " + ex.GetBaseException().Message, true);
        }
    }

    private async Task RestartBrokerAfterAndroidRequestAsync(LoopbackMqttBrokerHost currentBroker, MqttBusinessBusConnection service, DateTimeOffset expiresAtUtc)
    {
        await Task.Delay(350);
        if (expiresAtUtc <= DateTimeOffset.UtcNow) return;
        await RestartBrokerCoreAsync(currentBroker, service, true);
    }

    private async Task RestartBrokerFromUiAsync()
    {
        if (broker is null || windowsBus is null) return;
        await RestartBrokerCoreAsync(broker, windowsBus, false);
    }

    private async Task RestartBrokerCoreAsync(LoopbackMqttBrokerHost currentBroker, MqttBusinessBusConnection service, bool requireAndroidResubscription)
    {
        if (!Dispatcher.CheckAccess())
        {
            Task uiTask = await Dispatcher.InvokeAsync(() => RestartBrokerCoreAsync(currentBroker, service, requireAndroidResubscription)).Task;
            await uiTask;
            return;
        }
        if (busy || disposed) return;
        busy = true;
        UpdateButtons();
        await lifecycleGate.WaitAsync();
        try
        {
            if (disposed || !ReferenceEquals(broker, currentBroker) || !ReferenceEquals(windowsBus, service)) return;
            brokerStatus.Text = "Broker：正在重启；等待 Windows 与 Android 客户端恢复…";
            brokerStatus.Foreground = muted;
            await currentBroker.StopAsync();
            await WaitForStateAsync(service, MqttBusConnectionState.Reconnecting, TimeSpan.FromSeconds(8));
            await currentBroker.StartAsync();
            await WaitForStateAsync(service, MqttBusConnectionState.Connected, TimeSpan.FromSeconds(15));
            await WaitForBrokerSubscriptionsAsync(currentBroker, service.ClientId, RequiredWindowsSubscriptions, TimeSpan.FromSeconds(15));
            if (requireAndroidResubscription)
                await WaitForBrokerSubscriptionsAsync(currentBroker, AndroidClientId, RequiredAndroidSubscriptions, TimeSpan.FromSeconds(30));
            brokerStatus.Text = $"Broker：监听中\nIPv4 127.0.0.1:{currentBroker.Port}\nIPv6 ::1:{currentBroker.Port}\n匿名合成测试模式";
            brokerStatus.Foreground = foreground;
            UpdateBusinessStatus(requireAndroidResubscription
                ? "Broker restart completed; Windows and Android subscriptions were observed again."
                : "Broker restart completed; Windows subscriptions were observed again.", false);
        }
        catch (Exception ex)
        {
            brokerStatus.Text = "Broker：重启验证失败。\n" + ex.GetBaseException().Message;
            brokerStatus.Foreground = warning;
            UpdateBusinessStatus("Reconnect verification did not complete; keep the failure visible.", true);
        }
        finally
        {
            busy = false;
            lifecycleGate.Release();
            UpdateButtons();
        }
    }

    private async Task<IReadOnlyList<Exception>> DisposeEndpointsAfterStartFailureAsync()
    {
        refreshTimer.Stop();
        var failures = new List<Exception>();
        await CleanupOwnedEndpointsAsync(failures);
        return failures;
    }

    private async Task<IReadOnlyList<Exception>> CleanupOwnedEndpointsAsync(List<Exception> failures)
    {
        var service = windowsBus;
        if (service is not null)
        {
            var serviceFailures = await MqttBusResourceCleanup.StopAndDisposeAsync(
                "WEA MQTT client", () => service.StopAsync(), () => service.DisposeAsync().AsTask(), () => service.IsDisposed);
            failures.AddRange(serviceFailures.Failures);
            if (serviceFailures.ResourceReleased) windowsBus = null;
        }

        var current = broker;
        if (current is not null)
        {
            var brokerFailures = await MqttBusResourceCleanup.StopAndDisposeAsync(
                "MQTT broker", () => current.StopAsync(), () => current.DisposeAsync().AsTask(), () => current.IsDisposed);
            failures.AddRange(brokerFailures.Failures);
            if (brokerFailures.ResourceReleased) broker = null;
        }

        if (windowsBus is null && broker is null)
        {
            mqttPortLease?.Dispose();
            mqttPortLease = null;
        }
        return failures;
    }

    private static string FormatFailures(IEnumerable<Exception> failures) => string.Join(Environment.NewLine,
        failures.SelectMany(failure => failure is AggregateException aggregate ? (IEnumerable<Exception>)aggregate.Flatten().InnerExceptions : new[] { failure })
            .Select(failure => failure.Message));

    private static bool CanBindLoopbackEndpoints(int port)
    {
        using var ipv4 = new TcpListener(IPAddress.Loopback, port);
        using var ipv6 = new TcpListener(IPAddress.IPv6Loopback, port);
        try
        {
            ipv4.Start();
            ipv6.Start();
            return true;
        }
        catch (SocketException) { return false; }
        finally
        {
            ipv6.Stop();
            ipv4.Stop();
        }
    }

    private void UpdateBusinessStatus(string message, bool isError)
    {
        Action update = () =>
        {
            businessStatus.Text = "业务执行：" + message;
            businessStatus.Foreground = isError ? warning : foreground;
        };
        if (Dispatcher.CheckAccess()) update();
        else if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(update);
    }

    private static async Task WaitForStateAsync(MqttBusinessBusConnection client, MqttBusConnectionState state, TimeSpan timeout)
    {
        var timer = Stopwatch.StartNew();
        while (client.Status.State != state)
        {
            if (timer.Elapsed >= timeout) throw new TimeoutException("Timed out waiting for MQTT state " + state + ".");
            await Task.Delay(25);
        }
    }

    private static async Task WaitForBrokerSubscriptionsAsync(LoopbackMqttBrokerHost host, string clientId, string[] topics, TimeSpan timeout)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            var clients = await host.GetConnectedClientsAsync();
            var observed = clients.FirstOrDefault(client => client.ClientId == clientId);
            if (observed is not null && topics.All(observed.SubscribedTopics.Contains)) return;
            if (timer.Elapsed >= timeout) throw new TimeoutException("Broker did not observe all required subscriptions for " + clientId + ".");
            await Task.Delay(25);
        } while (true);
    }

    private async Task StopBrokerAsync()
    {
        if (busy) return;
        busy = true;
        UpdateButtons();
        await lifecycleGate.WaitAsync();
        try
        {
            await StopBrokerCoreAsync();
        }
        catch (Exception ex)
        {
            brokerStatus.Text = "Broker：清理未完成；资源保留供重试，端口释放状态未知。\n" + FormatFailures(new[] { ex });
            brokerStatus.Foreground = warning;
        }
        finally
        {
            busy = false;
            lifecycleGate.Release();
            UpdateButtons();
        }
    }

    private async Task StopBrokerCoreAsync()
    {
        refreshTimer.Stop();
        int? stoppedPort = mqttPortLease?.Port;
        var failures = new List<Exception>();
        await CleanupOwnedEndpointsAsync(failures);
        bool resourcesReleased = windowsBus is null && broker is null && mqttPortLease is null;
        if (!resourcesReleased)
        {
            brokerStatus.Text = "Broker：清理未完成；未释放的资源与端口租约保留供重试。\n" + FormatFailures(failures);
            brokerStatus.Foreground = warning;
            throw new AggregateException("MQTT broker shutdown could not be confirmed; unresolved resources were retained.", failures);
        }
        bool portReleased = !stoppedPort.HasValue || CanBindLoopbackEndpoints(stoppedPort.Value);
        if (failures.Count > 0)
        {
            brokerStatus.Text = portReleased
                ? "Broker：资源已释放，IPv4 / IPv6 回环端口已确认可用；清理操作曾报错：\n" + FormatFailures(failures)
                : "Broker：WEA 资源已释放；回环端口探测失败，可能已被其他程序占用。清理操作曾报错：\n" + FormatFailures(failures);
            brokerStatus.Foreground = warning;
        }
        else
        {
            brokerStatus.Text = portReleased ? "Broker：已停止；IPv4 / IPv6 回环端口已确认可用。" : "Broker：WEA 资源已清理；回环端口探测失败，端口可能已被其他程序占用。";
            brokerStatus.Foreground = portReleased ? muted : warning;
        }
        connectionStatus.Text = "MQTT Connected：无客户端连接。";
        windowsBusStatus.Text = "WEA MQTT 客户端：已停止。";
        clientStatus.Text = "Broker 侧订阅观察：无。";
        businessStatus.Text = "业务执行：无。";
        businessStatus.Foreground = muted;
        syntheticMode.IsChecked = false;
    }

    private async Task RefreshClientsAsync()
    {
        var current = broker;
        if (current is null || busy || Interlocked.Exchange(ref refreshInFlight, 1) != 0) return;
        try
        {
            var clients = await current.GetConnectedClientsAsync();
            if (!ReferenceEquals(broker, current)) return;
            connectionStatus.Text = clients.Count == 0
                ? "MQTT Connected：等待客户端连接。"
                : $"MQTT Connected：{clients.Count} 个客户端。";
            var service = windowsBus;
            var serviceSnapshot = service is null ? null : clients.FirstOrDefault(client => client.ClientId == service.ClientId);
            if (service is null)
            {
                windowsBusStatus.Text = "WEA MQTT 客户端：已停止。";
            }
            else
            {
                int readyTopics = serviceSnapshot is null ? 0 : RequiredWindowsTopics.Count(serviceSnapshot.SubscribedTopics.Contains);
                bool subscriptionsReady = readyTopics == RequiredWindowsTopics.Length && serviceSnapshot.SubscribedTopics.Contains(ResponseSubscription);
                windowsBusStatus.Text = subscriptionsReady
                    ? "WEA MQTT 客户端：Connected；Broker 已观察到 3 个业务订阅及响应 Topic。"
                    : $"WEA MQTT 客户端：{service.Status.State}；Broker 已观察到业务订阅 {readyTopics}/3。";
                windowsBusStatus.Foreground = subscriptionsReady ? foreground : muted;
            }
            clientStatus.Text = clients.Count == 0
                ? "Broker 侧订阅观察：无。"
                : string.Join(Environment.NewLine, clients.Select(client =>
                    client.ClientId + " · Broker 收到订阅 " + client.SubscribedTopics.Count + " 项" +
                    (client.SubscribedTopics.Count == 0 ? string.Empty : "\n  " + string.Join("\n  ", client.SubscribedTopics))));
            clientStatus.Foreground = muted;
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(broker, current))
            {
                connectionStatus.Text = "MQTT Connected：状态查询失败。";
                clientStatus.Text = ex.GetBaseException().Message;
                clientStatus.Foreground = warning;
            }
        }
        finally { Interlocked.Exchange(ref refreshInFlight, 0); }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        await lifecycleGate.WaitAsync();
        try
        {
            if (disposed) return;
            disposed = true;
            refreshTimer.Stop();
            await StopBrokerCoreAsync();
        }
        finally { lifecycleGate.Release(); }
    }

    private void UpdateButtons()
    {
        startButton.IsEnabled = !disposed && !busy && !HasActiveResources && syntheticMode.IsChecked == true;
        stopButton.IsEnabled = !disposed && !busy && HasActiveResources;
        restartButton.IsEnabled = !disposed && !busy && broker is not null && windowsBus is not null;
        syntheticMode.IsEnabled = !disposed && !HasActiveResources && !busy;
    }

    private static TextBlock Text(string text, double size, Brush color) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = color,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 5, 0, 0)
    };

    private static Border Card(UIElement child) => new()
    {
        Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#242424")),
        CornerRadius = new CornerRadius(14),
        Padding = new Thickness(18),
        Margin = new Thickness(0, 12, 0, 0),
        Child = child
    };

    private static Button Button(string caption) => new Wpf.Ui.Controls.Button
    {
        Content = caption,
        Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F4F4F4")),
        Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#34302D")),
        Padding = new Thickness(14, 9, 14, 9),
        Margin = new Thickness(0, 5, 8, 5),
        Cursor = System.Windows.Input.Cursors.Hand
    };
}
