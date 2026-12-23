using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Globalization;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using Wea.Core;
using Wea.MqttBus;

static class Program
{
    private static int checks;

    static async Task<int> Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--phone-host") return await RunPhoneHostAsync();
        if (args.Length == 1 && args[0] == "--clipboard-cross-process") return await RunClipboardCrossProcessAsync();
        try
        {
            await RunCleanupFailureChecksAsync();
            await RunMonitorChecksAsync();
            await RunMonitorBrokerChecksAsync();
            await RunClipboardBrokerChecksAsync();
            await RunDesktopOnlyClipboardChecksAsync();
            await RunClipboardSenderChecksAsync();
            RunDeliveryPolicyChecks();
            await RunAuthorizationPolicyChecksAsync();
            await RunBrokerPortConflictAndRestartChecksAsync();
            int port = ReserveLoopbackPort();
            await using var broker = new LoopbackMqttBrokerHost(port);
            Check(broker.BoundAddress.Equals(IPAddress.Loopback), "broker is bound to IPv4 loopback");
            Check(broker.BoundIPv6Address.Equals(IPAddress.IPv6Loopback), "broker is bound to IPv6 loopback");
            await broker.StartAsync();
            Check(broker.IsRunning, "broker reports running only after both loopback endpoints start");
            Check(CanConnect(IPAddress.Loopback, port) && CanConnect(IPAddress.IPv6Loopback, port), "broker accepts TCP connections on IPv4 and IPv6 loopback");
            bool rejectedDuplicateStart = false;
            try { await broker.StartAsync(); }
            catch (InvalidOperationException) { rejectedDuplicateStart = true; }
            Check(rejectedDuplicateStart && broker.IsRunning, "duplicate start is rejected without stopping the active broker");

            await using var serviceBus = new MqttBusinessBusConnection("wea-synthetic-service", port);
            await serviceBus.StartAsync();
            await using var requester = new MqttBusinessBusConnection("wea-synthetic-device", port);
            await requester.StartAsync();
            await WaitUntilAsync(() => serviceBus.Status.State == MqttBusConnectionState.Connected && requester.Status.State == MqttBusConnectionState.Connected, TimeSpan.FromSeconds(10));

            var greeting = new SyntheticGreetingHandler(serviceBus);
            var state = new SyntheticStateHandler(serviceBus);
            await greeting.StartAsync();
            await state.StartAsync();
            await WaitForBrokerSubscriptionsAsync(broker, serviceBus.ClientId, new[] { "wea/synthetic/greeting", "wea/synthetic/state" }, TimeSpan.FromSeconds(5));

            bool rejectedMismatchedReplyRoute = false;
            try
            {
                await serviceBus.PublishAsync("wea/synthetic/probe", new byte[] { 0x01 }, "not-the-route-id", "wea/bus/replies/wea-synthetic-service/different-id");
            }
            catch (ArgumentException) { rejectedMismatchedReplyRoute = true; }
            Check(rejectedMismatchedReplyRoute, "reserved response topic must match client and correlation ID");

            var greetingReply = await requester.RequestAsync("wea/synthetic/greeting", Encoding.UTF8.GetBytes("{\"text\":\"hello\"}"), TimeSpan.FromSeconds(5));
            Check(greetingReply.CorrelationId is not null, "MQTT 5 correlation data returned");
            Check(!string.IsNullOrWhiteSpace(greetingReply.MessageId) && greetingReply.ExpiresAtUtc > DateTimeOffset.UtcNow, "messages carry a delivery identity and live absolute expiry");
            using (var json = JsonDocument.Parse(greetingReply.Payload))
            {
                Check(json.RootElement.GetProperty("handler").GetString() == "greeting", "first synthetic handler replies");
                Check(json.RootElement.GetProperty("text").GetString() == "hello", "JSON payload is preserved");
            }

            var stateReply = await requester.RequestAsync("wea/synthetic/state", new byte[] { 0x10, 0x20 }, TimeSpan.FromSeconds(5));
            Check(stateReply.Payload.SequenceEqual(new byte[] { 0xA1, 0xB2, 0xC3 }), "second synthetic handler carries binary payload");
            Check(greeting.Received == 1 && state.Received == 1, "both independent handlers received one request");

            int additionalStateCalls = 0;
            Func<MqttBusMessage, CancellationToken, Task> additionalStateHandler = (_, _) => { Interlocked.Increment(ref additionalStateCalls); return Task.CompletedTask; };
            await serviceBus.SubscribeAsync("wea/synthetic/state", additionalStateHandler);
            await requester.RequestAsync("wea/synthetic/state", new byte[] { 0x10, 0x20 }, TimeSpan.FromSeconds(5));
            Check(additionalStateCalls == 1, "a second module can share an existing exact-topic subscription");
            Check(await serviceBus.UnsubscribeAsync("wea/synthetic/state", additionalStateHandler), "handler can unregister independently");
            await requester.RequestAsync("wea/synthetic/state", new byte[] { 0x10, 0x20 }, TimeSpan.FromSeconds(5));
            Check(additionalStateCalls == 1 && state.Received == 3, "unregister leaves the other module's shared-topic handler active");

            var ids = (await broker.GetConnectedClientsAsync()).Select(client => client.ClientId).ToArray();
            Check(ids.Length == 2 && ids.Contains(serviceBus.ClientId) && ids.Contains(requester.ClientId), "two handlers share one service MQTT connection");

            var expiredRequest = new MqttBusMessage("wea/synthetic/probe", new byte[] { 1 }, "expired", "wea/bus/replies/" + serviceBus.ClientId + "/expired", "expired-message", DateTimeOffset.UtcNow.AddMilliseconds(-1));
            bool expiredReplyRejected = false;
            try { await serviceBus.ReplyAsync(expiredRequest, new byte[] { 2 }); }
            catch (TimeoutException) { expiredReplyRejected = true; }
            Check(expiredReplyRejected, "a handler cannot queue a response after the request deadline");

            int lateCalls = 0;
            int duplicateCalls = 0;
            Func<MqttBusMessage, CancellationToken, Task> lateHandler = (_, _) => { Interlocked.Increment(ref lateCalls); return Task.CompletedTask; };
            Func<MqttBusMessage, CancellationToken, Task> duplicateHandler = (_, _) => { Interlocked.Increment(ref duplicateCalls); return Task.CompletedTask; };
            await serviceBus.SubscribeAsync("wea/synthetic/expiry", lateHandler);
            await serviceBus.SubscribeAsync("wea/synthetic/dedupe", duplicateHandler);
            await WaitForBrokerSubscriptionsAsync(broker, serviceBus.ClientId, new[] { "wea/synthetic/expiry", "wea/synthetic/dedupe" }, TimeSpan.FromSeconds(5));
            using (var probe = new MqttFactory().CreateMqttClient())
            {
                var options = new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithClientId("wea-expiry-probe").WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V500).Build();
                await probe.ConnectAsync(options);
                var expired = new MqttApplicationMessageBuilder().WithTopic("wea/synthetic/expiry").WithPayload(new byte[] { 3 })
                    .WithQualityOfServiceLevel(MQTTnet.Protocol.MqttQualityOfServiceLevel.AtLeastOnce).WithMessageExpiryInterval(60)
                    .WithUserProperty("wea-message-id", "expired-probe")
                    .WithUserProperty("wea-expires-at-utc-ms", DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)).Build();
                await probe.PublishAsync(expired);
                var duplicate = new MqttApplicationMessageBuilder().WithTopic("wea/synthetic/dedupe").WithPayload(new byte[] { 4 })
                    .WithQualityOfServiceLevel(MQTTnet.Protocol.MqttQualityOfServiceLevel.AtLeastOnce).WithMessageExpiryInterval(60)
                    .WithUserProperty("wea-message-id", "same-qos1-delivery")
                    .WithUserProperty("wea-expires-at-utc-ms", DateTimeOffset.UtcNow.AddSeconds(60).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)).Build();
                await probe.PublishAsync(duplicate);
                await probe.PublishAsync(duplicate);
                await probe.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().Build());
            }
            await Task.Delay(250);
            Check(lateCalls == 0, "receiver drops an expired control message before dispatch");
            Check(duplicateCalls == 1, "repeated QoS 1 delivery identity dispatches one business handler call");

            long serviceEpoch = serviceBus.Status.ConnectionEpoch;
            long requesterEpoch = requester.Status.ConnectionEpoch;
            await broker.StopAsync();
            Check(!broker.IsRunning && CanBind(IPAddress.Loopback, port) && CanBind(IPAddress.IPv6Loopback, port), "normal stop releases IPv4 and IPv6 loopback ports");
            await WaitUntilAsync(() => serviceBus.Status.State == MqttBusConnectionState.Reconnecting && requester.Status.State == MqttBusConnectionState.Reconnecting, TimeSpan.FromSeconds(8));
            bool disconnectedPublishRejected = false;
            try { await requester.PublishAsync("wea/synthetic/offline", new byte[] { 1 }); }
            catch (InvalidOperationException) { disconnectedPublishRejected = true; }
            Check(disconnectedPublishRejected, "publish during broker loss is rejected instead of queued for stale delivery");
            await broker.StartAsync();
            await WaitUntilAsync(() => serviceBus.Status.State == MqttBusConnectionState.Connected && requester.Status.State == MqttBusConnectionState.Connected && serviceBus.Status.ConnectionEpoch > serviceEpoch && requester.Status.ConnectionEpoch > requesterEpoch, TimeSpan.FromSeconds(15));
            await WaitForBrokerSubscriptionsAsync(broker, serviceBus.ClientId, new[] { "wea/synthetic/greeting", "wea/synthetic/state" }, TimeSpan.FromSeconds(5));

            var afterReconnect = await requester.RequestAsync("wea/synthetic/greeting", Encoding.UTF8.GetBytes("{\"text\":\"again\"}"), TimeSpan.FromSeconds(5));
            using (var json = JsonDocument.Parse(afterReconnect.Payload))
            {
                Check(json.RootElement.GetProperty("text").GetString() == "again", "synthetic request succeeds after library-managed reconnect and resubscribe");
            }
            Check(greeting.Received == 2, "existing handler remains attached after reconnect");
            Check(await state.StopAsync(), "last module on a topic can unregister");
            await WaitForBrokerUnsubscriptionAsync(broker, serviceBus.ClientId, "wea/synthetic/state", TimeSpan.FromSeconds(5));
            var greetingAfterOtherUnsubscribe = await requester.RequestAsync("wea/synthetic/greeting", Encoding.UTF8.GetBytes("{\"text\":\"still-active\"}"), TimeSpan.FromSeconds(5));
            using (var json = JsonDocument.Parse(greetingAfterOtherUnsubscribe.Payload))
            {
                Check(json.RootElement.GetProperty("text").GetString() == "still-active" && greeting.Received == 3,
                    "stopping one business subscription leaves another topic subscribed and responsive");
            }
            bool stateTimedOutAfterUnsubscribe = false;
            try { await requester.RequestAsync("wea/synthetic/state", new byte[] { 0x10, 0x20 }, TimeSpan.FromSeconds(1)); }
            catch (TimeoutException) { stateTimedOutAfterUnsubscribe = true; }
            Check(stateTimedOutAfterUnsubscribe, "last handler removal stops topic delivery and business response");

            Console.WriteLine($"PASS: {checks} synthetic MQTT bus checks; clients={ids.Length}; reconnect epochs={serviceEpoch}->{serviceBus.Status.ConnectionEpoch}");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"FAIL: {error}");
            return 1;
        }
    }

    static void Check(bool value, string reason)
    {
        checks++;
        if (!value) throw new InvalidOperationException(reason);
    }

    static async Task RunMonitorChecksAsync()
    {
        using var monitor = new MqttBusMonitor();
        var device = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var messageId = Guid.NewGuid().ToString("N");
        var payload = Encoding.UTF8.GetBytes("{\"type\":\"notification\",\"version\":1,\"eventId\":\"" + eventId.ToString("D") +
            "\",\"title\":\"SECRET_NEVER_CAPTURE\",\"password\":\"CREDENTIAL_NEVER_CAPTURE\"}");
        var message = new MqttApplicationMessageBuilder().WithTopic($"wea/devices/{device:D}/notifications")
            .WithPayload(payload).WithUserProperty("wea-message-id", messageId)
            .WithUserProperty("wea-expires-at-utc-ms", "1234567890123")
            .WithUserProperty("password", "PROPERTY_NEVER_CAPTURE").Build();
        monitor.Capture("已认证设备", message);
        await WaitUntilAsync(() => monitor.Snapshot().Length == 1, TimeSpan.FromSeconds(2));
        var row = monitor.Snapshot().Single();
        string serialized = JsonSerializer.Serialize(row);
        Check(row.Type == "notification" && row.Projection.Contains(eventId.ToString("N")) && row.Properties.Contains(messageId), "monitor retains only validated notification correlation projection");
        Check(!serialized.Contains("SECRET_NEVER_CAPTURE") && !serialized.Contains("CREDENTIAL_NEVER_CAPTURE") && !serialized.Contains("PROPERTY_NEVER_CAPTURE"), "monitor excludes notification text, credentials and unlisted properties");
        var unknown = new MqttApplicationMessageBuilder().WithTopic($"wea/devices/{device:D}/commands")
            .WithPayload(Encoding.UTF8.GetBytes("{\"type\":\"pairing\",\"secret\":\"NEVER_CAPTURE\"}")).Build();
        monitor.Capture("本机 WEA", unknown);
        await WaitUntilAsync(() => monitor.Snapshot().Length == 2, TimeSpan.FromSeconds(2));
        Check(monitor.Snapshot().Last().Type == "未知" && !JsonSerializer.Serialize(monitor.Snapshot()).Contains("NEVER_CAPTURE"), "unknown pairing payload remains a length-only placeholder");
        var pairing = new MqttApplicationMessageBuilder().WithTopic("wea/pair/credentials").WithPayload("CREDENTIAL_NEVER_CAPTURE").Build();
        monitor.Capture("本机 WEA", pairing);
        await Task.Delay(50);
        Check(monitor.Snapshot().Length == 2, "pairing and credential topics are not captured");
        var invalidProperties = new MqttApplicationMessageBuilder().WithTopic($"wea/devices/{device:D}/commands")
            .WithPayload(new byte[] { 1, 2, 3 }).WithUserProperty("wea-message-id", "NOT_A_VALID_ID_SECRET").Build();
        monitor.Capture("本机 WEA", invalidProperties);
        await WaitUntilAsync(() => monitor.Snapshot().Length == 3, TimeSpan.FromSeconds(2));
        Check(!JsonSerializer.Serialize(monitor.Snapshot()).Contains("NOT_A_VALID_ID_SECRET"), "invalid MQTT property is never retained");
        var ack = new MqttApplicationMessageBuilder().WithTopic($"wea/devices/{device:D}/commands")
            .WithPayload(Encoding.UTF8.GetBytes("{\"type\":\"notification-ack\",\"eventId\":\"" + eventId.ToString("D") + "\",\"result\":\"toast-submitted\"}")).Build();
        var catalog = new MqttApplicationMessageBuilder().WithTopic($"wea/devices/{device:D}/commands")
            .WithPayload(Encoding.UTF8.GetBytes("{\"type\":\"app-catalog-response\",\"version\":1,\"apps\":[{\"label\":\"CATALOG_PRIVATE\"},{}]}")).Build();
        monitor.Capture("本机 WEA", ack); monitor.Capture("本机 WEA", catalog);
        await WaitUntilAsync(() => monitor.Snapshot().Length == 5, TimeSpan.FromSeconds(2));
        Check(monitor.Snapshot().Any(r => r.Type == "notification-ack" && r.Projection.Contains(eventId.ToString("N"))) &&
              monitor.Snapshot().Any(r => r.Type == "app-catalog-response" && r.Projection.Contains("count=2")) &&
              !JsonSerializer.Serialize(monitor.Snapshot()).Contains("CATALOG_PRIVATE"), "ACK and catalog count are projected without labels");
        var oversized = new MqttApplicationMessageBuilder().WithTopic($"wea/devices/{device:D}/notifications").WithPayload(new byte[4097]).Build();
        monitor.Capture("已认证设备", oversized);
        await WaitUntilAsync(() => monitor.Snapshot().Length == 6, TimeSpan.FromSeconds(2));
        Check(monitor.Snapshot().Last().Length == 4097 && monitor.Snapshot().Last().Projection.Contains("隐藏"), "oversized payload records only length and placeholder");
        var correlationId = Guid.NewGuid(); var largeMessageId = Guid.NewGuid();
        var largeReply = new MqttApplicationMessageBuilder().WithTopic($"wea/bus/replies/wea-host/{correlationId:D}")
            .WithPayload(new byte[4097]).WithCorrelationData(Encoding.ASCII.GetBytes(correlationId.ToString("D").ToUpperInvariant()))
            .WithUserProperty("wea-message-id", largeMessageId.ToString("D")).Build();
        monitor.Capture("已认证设备", largeReply);
        await WaitUntilAsync(() => monitor.Snapshot().Length == 7, TimeSpan.FromSeconds(2));
        var largeRow = monitor.Snapshot().Last();
        Check(largeRow.Type == "未知" && largeRow.Stage == "授权后发布" && largeRow.Length == 4097 &&
              largeRow.Topic.EndsWith(correlationId.ToString("N")) && largeRow.Properties.Contains(correlationId.ToString("N")) &&
              largeRow.Properties.Contains(largeMessageId.ToString("N")), "large reply retains validated N/D IDs and stage without scanning payload");
        for (int i = 0; i < 1000; i++) monitor.Capture("本机 WEA", message);
        monitor.Clear();
        await Task.Delay(100);
        Check(monitor.Snapshot().Length == 0, "Clear discards queued older-generation entries");
        var producer = Task.Run(() => { for (int i = 0; i < 5000; i++) monitor.Capture("本机 WEA", message); });
        monitor.Dispose();
        await producer;
        await Task.Delay(50);
        Check(monitor.Snapshot().Length == 0, "Stop clears records and rejects racing producer");
    }

    static async Task RunMonitorBrokerChecksAsync()
    {
        int port = ReserveLoopbackPort();
        string deviceId = Guid.NewGuid().ToString("D");
        string hostPassword = Guid.NewGuid().ToString("N"), devicePassword = Guid.NewGuid().ToString("N");
        var policy = new MqttBusAuthorizationPolicy(new[] {
            new MqttBusCredentialBinding("wea-host", MqttBusPrincipalKind.Host, "host-test", hostPassword),
            new MqttBusCredentialBinding(deviceId, MqttBusPrincipalKind.Device, "device-test", devicePassword) });
        await using var broker = new LoopbackMqttBrokerHost(port, policy);
        await broker.StartAsync();
        using var monitor = new MqttBusMonitor();
        Check(broker.AttachMonitor(monitor), "monitor attaches to running authenticated broker");
        await using var host = new MqttBusinessBusConnection("monitor-host", port, credentials: new MqttBusClientCredentials("wea-host", "host-test", hostPassword));
        await using var device = new MqttBusinessBusConnection("monitor-device", port, credentials: new MqttBusClientCredentials(deviceId, "device-test", devicePassword));
        await host.StartAsync(); await device.StartAsync();
        await WaitUntilAsync(() => host.Status.State == MqttBusConnectionState.Connected && device.Status.State == MqttBusConnectionState.Connected, TimeSpan.FromSeconds(5));
        int received = 0;
        string topic = $"wea/devices/{deviceId}/notifications";
        await host.SubscribeAsync(topic, (_, _) => { Interlocked.Increment(ref received); return Task.CompletedTask; });
        await WaitForBrokerSubscriptionAsync(broker, host.ClientId, topic, TimeSpan.FromSeconds(5));
        byte[] payload = Encoding.UTF8.GetBytes("{\"type\":\"notification\",\"version\":1,\"eventId\":\"" + Guid.NewGuid().ToString("D") + "\",\"title\":\"PRIVATE_SYNTHETIC\"}");
        await device.PublishAsync(topic, payload);
        await WaitUntilAsync(() => Volatile.Read(ref received) == 1 && monitor.Snapshot().Length == 1, TimeSpan.FromSeconds(5));
        Check(monitor.Snapshot()[0].Type == "notification" && !JsonSerializer.Serialize(monitor.Snapshot()).Contains("PRIVATE_SYNTHETIC"), "authorized broker hook observes projection while original delivery succeeds");
        broker.DetachMonitor(monitor); monitor.Dispose();
        await device.PublishAsync(topic, payload);
        await WaitUntilAsync(() => Volatile.Read(ref received) == 2, TimeSpan.FromSeconds(5));
        Check(monitor.Snapshot().Length == 0, "stopped monitor leaves normal subscription delivery intact");
    }

    private static async Task RunDesktopOnlyClipboardChecksAsync()
    {
        int port = ReserveLoopbackPort();
        string key = Guid.NewGuid().ToString("N");
        var policy = new MqttBusAuthorizationPolicy(new[] {
            new MqttBusCredentialBinding("host", MqttBusPrincipalKind.Host, "host-user", key),
            new MqttBusCredentialBinding("device-a", MqttBusPrincipalKind.Device, "a-user", key),
            new MqttBusCredentialBinding("device-b", MqttBusPrincipalKind.Device, "b-user", key),
        }, passiveClipboardReceiverIdentity: "device-a");
        await using var broker = new LoopbackMqttBrokerHost(port, policy);
        await broker.StartAsync();
        using var host = new MqttFactory().CreateMqttClient();
        using var paired = new MqttFactory().CreateMqttClient();
        using var other = new MqttFactory().CreateMqttClient();
        async Task Connect(IMqttClient client, string id, string user) =>
            await client.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithClientId(id).WithProtocolVersion(MqttProtocolVersion.V500).WithCredentials(user, key).Build());
        await Connect(host, "passive-host", "host-user");
        await Connect(paired, "passive-phone", "a-user");
        await Connect(other, "other-phone", "b-user");
        const string topic = "wea/clipboard/device-a/to-device/text";
        var exact = new MqttClientSubscribeOptionsBuilder().WithTopicFilter(topic, MqttQualityOfServiceLevel.AtLeastOnce).Build();
        async Task<MqttClientPublishResult> Send() => await host.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload("synthetic").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
        Check((await paired.SubscribeAsync(exact)).Items.Single().ResultCode == MqttClientSubscribeResultCode.GrantedQoS1, "paired passive receiver subscribes before first desktop click");
        Check((await other.SubscribeAsync(exact)).Items.Single().ResultCode == MqttClientSubscribeResultCode.NotAuthorized, "passive receiver on a different paired identity denied");
        Check((await Send()).ReasonCode == MqttClientPublishReasonCode.NotAuthorized, "passive subscription does not allow sending by default");
        var first = await broker.GetClipboardSubscriberAsync("device-a", topic);
        Check(first is not null, "evidence registered for exact passive receiver before grant");
        policy.SetClipboardDevice("device-a");
        Check((await Send()).IsSuccess && (await broker.GetClipboardSubscriberAsync("device-a", topic))?.ConnectionId == first!.ConnectionId, "first desktop grant sends without asking the phone to resubscribe");
        policy.SetClipboardDevice(null);
        Check((await Send()).ReasonCode == MqttClientPublishReasonCode.NotAuthorized, "desktop revoke still blocks all publishes");
        policy.SetClipboardDevice("device-a");
        Check((await Send()).IsSuccess && (await broker.GetClipboardSubscriberAsync("device-a", topic))?.ConnectionId == first!.ConnectionId, "desktop regrant does not require Android switch");
        await paired.DisconnectAsync();
        await WaitUntilAsync(() => broker.GetClipboardSubscriberAsync("device-a", topic).GetAwaiter().GetResult() is null, TimeSpan.FromSeconds(5));
        Check(await broker.GetClipboardSubscriberAsync("device-a", topic) is null, "disconnect removes passive receiver evidence");
    }

    static async Task RunClipboardBrokerChecksAsync()
    {
        int port = ReserveLoopbackPort();
        await using (var disconnected = new MqttBusinessBusConnection("clipboard-disconnected", port))
        {
            var sender = new MqttSyntheticClipboardSender(disconnected, Guid.NewGuid());
            bool disabled = false, offline = false;
            try { await sender.SendAsync(); } catch (InvalidOperationException) { disabled = true; }
            sender.Enabled = true;
            try { await sender.SendAsync(); } catch (InvalidOperationException) { offline = true; }
            Check(disabled && offline, "synthetic sender defaults off and does not queue while disconnected");
        }
        string hostPassword = Guid.NewGuid().ToString("N"), aPassword = Guid.NewGuid().ToString("N"), bPassword = Guid.NewGuid().ToString("N");
        var policy = new MqttBusAuthorizationPolicy(new[] {
            new MqttBusCredentialBinding("host", MqttBusPrincipalKind.Host, "host-user", hostPassword),
            new MqttBusCredentialBinding("device-a", MqttBusPrincipalKind.Device, "a-user", aPassword),
            new MqttBusCredentialBinding("device-b", MqttBusPrincipalKind.Device, "b-user", bPassword) }, "device-a");
        await using var broker = new LoopbackMqttBrokerHost(port, policy);
        await broker.StartAsync();
        using var monitor = new MqttBusMonitor();
        Check(broker.AttachMonitor(monitor), "clipboard test monitor attached");
        using var host = new MqttFactory().CreateMqttClient();
        using var deviceA = new MqttFactory().CreateMqttClient();
        using var deviceB = new MqttFactory().CreateMqttClient();
        async Task Connect(IMqttClient client, string id, string user, string password) =>
            await client.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithClientId(id).WithProtocolVersion(MqttProtocolVersion.V500).WithCredentials(user, password).Build());
        await Connect(host, "clipboard-host", "host-user", hostPassword);
        await Connect(deviceA, "clipboard-a", "a-user", aPassword);
        await Connect(deviceB, "clipboard-b", "b-user", bPassword);
        int received = 0;
        deviceA.ApplicationMessageReceivedAsync += _ => { Interlocked.Increment(ref received); return Task.CompletedTask; };
        const string textTopic = "wea/clipboard/device-a/to-device/text", pngTopic = "wea/clipboard/device-a/to-device/png";
        foreach (var topic in new[] { textTopic, pngTopic })
        {
            var sub = await deviceA.SubscribeAsync(new MqttClientSubscribeOptionsBuilder().WithTopicFilter(topic, MqttQualityOfServiceLevel.AtLeastOnce).Build());
            Check(sub.Items.Single().ResultCode == MqttClientSubscribeResultCode.GrantedQoS1, "selected device subscription accepted");
        }
        var cross = await deviceB.SubscribeAsync(new MqttClientSubscribeOptionsBuilder().WithTopicFilter(textTopic, MqttQualityOfServiceLevel.AtLeastOnce).Build());
        var wildcard = await deviceA.SubscribeAsync(new MqttClientSubscribeOptionsBuilder().WithTopicFilter("wea/clipboard/#", MqttQualityOfServiceLevel.AtLeastOnce).Build());
        Check(cross.Items.Single().ResultCode == MqttClientSubscribeResultCode.NotAuthorized && wildcard.Items.Single().ResultCode == MqttClientSubscribeResultCode.NotAuthorized, "broker denies cross-device and wildcard subscriptions");
        foreach (var topic in new[] { textTopic, pngTopic })
        {
            var result = await host.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload("SYNTHETIC_PRIVATE_SENTINEL").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
            Check(result.IsSuccess, "authorized clipboard message delivered by broker");
        }
        await WaitUntilAsync(() => Volatile.Read(ref received) == 2, TimeSpan.FromSeconds(5));
        var retained = await host.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(textTopic).WithPayload("synthetic").WithRetainFlag().WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
        var reverse = await deviceA.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(textTopic).WithPayload("synthetic").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
        Check(retained.ReasonCode == MqttClientPublishReasonCode.NotAuthorized && reverse.ReasonCode == MqttClientPublishReasonCode.NotAuthorized, "broker rejects retained and reverse publications");
        Check(monitor.CaptureCalls == 0 && monitor.Snapshot().Length == 0 && !JsonSerializer.Serialize(monitor.Snapshot()).Contains("SYNTHETIC_PRIVATE_SENTINEL"), "clipboard text and png bypass monitor entry and export");
        policy.SetClipboardDevice(null);
        var closed = await host.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(textTopic).WithPayload("synthetic").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
        Check(closed.ReasonCode == MqttClientPublishReasonCode.NotAuthorized && broker.IsRunning, "disabling clipboard denies publish without stopping shared broker");
        bool current = true;
        policy.SetClipboardDevice("device-a", () => current);
        var allowedAgain = await host.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(textTopic).WithPayload("synthetic").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
        current = false;
        var invalidated = await host.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(textTopic).WithPayload("synthetic").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
        current = true;
        var stale = await host.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(textTopic).WithPayload("synthetic").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
        Check(allowedAgain.IsSuccess && invalidated.ReasonCode == MqttClientPublishReasonCode.NotAuthorized && stale.ReasonCode == MqttClientPublishReasonCode.NotAuthorized, "selection invalidation revokes clipboard even after selection returns");
        policy.SetClipboardDevice("device-a");
        Check(await broker.GetClipboardSubscriberAsync("device-a", textTopic) is null, "re-enabling does not trust old subscription evidence");
        await deviceA.SubscribeAsync(new MqttClientSubscribeOptionsBuilder().WithTopicFilter(textTopic, MqttQualityOfServiceLevel.AtLeastOnce).Build());
        async Task<ClipboardSubscriptionReceipt?> FindReceipt(string device, string topic, bool expected)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            ClipboardSubscriptionReceipt? value;
            do { value = await broker.GetClipboardSubscriberAsync(device, topic); if ((value is not null) == expected) return value; await Task.Delay(30); } while (DateTime.UtcNow < deadline);
            throw new TimeoutException("Clipboard subscriber evidence did not reach expected state.");
        }
        var first = await FindReceipt("device-a", textTopic, true);
        Check(first is not null && first.ClientId == "clipboard-a" && await broker.GetClipboardSubscriberAsync("device-b", "wea/clipboard/device-b/to-device/text") is null, "evidence binds authorized topic to the authenticated selected device");
        long? epochBeforePause = policy.ClipboardPublishingEpoch("device-a");
        Check(epochBeforePause.HasValue && policy.SetClipboardPublishing("device-a", false), "bound receiver can pause publication");
        var paused = await host.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(textTopic).WithPayload("synthetic").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
        Check(paused.ReasonCode == MqttClientPublishReasonCode.NotAuthorized && policy.ClipboardPublishingEpoch("device-a") is null,
            "paused connection rejects every clipboard publication");
        Check((await FindReceipt("device-a", textTopic, true))!.ConnectionId == first!.ConnectionId,
            "pause holds exact same receiver subscription evidence");
        Check(!policy.SetClipboardPublishing("device-b", true) && policy.SetClipboardPublishing("device-a", true) &&
            policy.ClipboardPublishingEpoch("device-a") != epochBeforePause, "resume is bound and does not reuse an old send epoch");
        var resumed = await host.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(textTopic).WithPayload("synthetic").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
        Check(resumed.IsSuccess && (await FindReceipt("device-a", textTopic, true))!.ConnectionId == first.ConnectionId,
            "resume publishes to original live phone without another subscription");

        await deviceA.UnsubscribeAsync(new MqttClientUnsubscribeOptionsBuilder().WithTopicFilter(textTopic).Build());
        await FindReceipt("device-a", textTopic, false);
        Check(true, "unsubscribe immediately removes clipboard evidence");
        await deviceA.SubscribeAsync(new MqttClientSubscribeOptionsBuilder().WithTopicFilter(textTopic, MqttQualityOfServiceLevel.AtLeastOnce).Build());
        var sameConnection = await FindReceipt("device-a", textTopic, true);
        Check(sameConnection!.ConnectionId == first!.ConnectionId, "resubscription retains only the current connection identity");
        await deviceA.DisconnectAsync();
        await FindReceipt("device-a", textTopic, false);
        await Connect(deviceA, "clipboard-a", "a-user", aPassword);
        Check(await broker.GetClipboardSubscriberAsync("device-a", textTopic) is null, "same client ID reconnect does not reuse prior subscription evidence");
        await deviceA.SubscribeAsync(new MqttClientSubscribeOptionsBuilder().WithTopicFilter(textTopic, MqttQualityOfServiceLevel.AtLeastOnce).Build());
        var reconnected = await FindReceipt("device-a", textTopic, true);
        Check(reconnected!.ConnectionId != first.ConnectionId, "reconnection produces distinct subscription connection identity");
        using var duplicateDevice = new MqttFactory().CreateMqttClient();
        await Connect(duplicateDevice, "clipboard-a-second", "a-user", aPassword);
        await duplicateDevice.SubscribeAsync(new MqttClientSubscribeOptionsBuilder().WithTopicFilter(textTopic, MqttQualityOfServiceLevel.AtLeastOnce).Build());
        Check(await broker.GetClipboardSubscriberAsync("device-a", textTopic) is null, "multiple authenticated connections are ambiguous and rejected");
        await duplicateDevice.DisconnectAsync();
        await FindReceipt("device-a", textTopic, true);
        const string returnTopic = "wea/clipboard/device-a/to-host/text";
        var epoch = Guid.NewGuid();
        var returnPayload = new byte[24 + 9];
        epoch.TryWriteBytes(returnPayload.AsSpan(0, 16), bigEndian: true, out _);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(returnPayload.AsSpan(16, 8), 1);
        Encoding.UTF8.GetBytes("synthetic").CopyTo(returnPayload, 24);
        Task<MqttClientPublishResult> Return(IMqttClient sender, bool retained = false) =>
            sender.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(returnTopic).WithPayload(returnPayload)
                .WithRetainFlag(retained).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
        Check(!(await Return(deviceA)).IsSuccess, "reverse defaults off");
        var peer = await FindReceipt("device-a", textTopic, true) ?? throw new Exception("fixture peer absent");
        int acceptedReturns = 0;
        broker.SetReverseTextIngress(new ReverseTextIngress(peer, epoch, policy.ClipboardGeneration, text =>
        {
            if (text != "synthetic") return Task.FromResult(false);
            Interlocked.Increment(ref acceptedReturns);
            return Task.FromResult(true);
        }));
        var reverseSub = await deviceA.SubscribeAsync(new MqttClientSubscribeOptionsBuilder().WithTopicFilter(returnTopic).Build());
        Check(reverseSub.Items.Single().ResultCode == MqttClientSubscribeResultCode.NotAuthorized, "device cannot subscribe to reverse topic");
        Check(!(await Return(host)).IsSuccess && !(await Return(deviceB)).IsSuccess && !(await Return(deviceA, true)).IsSuccess,
            "reverse rejects host, another device and retained frames");
        var firstReturn = await Return(deviceA);
        Check(firstReturn.IsSuccess && acceptedReturns == 1, "reverse consumes MQTT frame only for exact authenticated peer");
        Check(!(await Return(deviceA)).IsSuccess && acceptedReturns == 1, "reverse sequence cannot replay");
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(returnPayload.AsSpan(16, 8), 2);
        Check((await Return(deviceA)).IsSuccess && acceptedReturns == 2, "new copy of identical text is accepted");
        policy.SetClipboardDevice(null);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(returnPayload.AsSpan(16, 8), 3);
        Check(!(await Return(deviceA)).IsSuccess && acceptedReturns == 2, "reverse rejects revoked selection");
        policy.SetClipboardDevice("device-a");
        await deviceA.SubscribeAsync(new MqttClientSubscribeOptionsBuilder().WithTopicFilter(textTopic, MqttQualityOfServiceLevel.AtLeastOnce).Build());
        await FindReceipt("device-a", textTopic, true);
        Check(!(await Return(deviceA)).IsSuccess && acceptedReturns == 2, "fresh subscription cannot resurrect an old reverse grant");
        var sinkEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sinkResult = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        broker.SetReverseTextIngress(new ReverseTextIngress(
            await FindReceipt("device-a", textTopic, true) ?? throw new Exception("fixture peer absent"),
            epoch, policy.ClipboardGeneration, _ =>
            {
                sinkEntered.TrySetResult();
                return sinkResult.Task;
            }));
        var pendingReturn = Return(deviceA);
        await sinkEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        bool prematureReceipt = pendingReturn.IsCompleted;
        sinkResult.SetResult(false);
        Check(!prematureReceipt && !(await pendingReturn).IsSuccess,
            "reverse receiver failure cannot be acknowledged as delivery while Windows is still applying text");
        broker.SetReverseTextIngress(null);
        Check(monitor.CaptureCalls == 0, "reverse bytes bypass monitor");
        policy.SetClipboardDevice("device-b");
        Check(await broker.GetClipboardSubscriberAsync("device-a", textTopic) is null, "device switch invalidates previous evidence even while connected");
    }

    static async Task<int> RunClipboardCrossProcessAsync()
    {
        const string deviceId = "6df1e097-2dac-4ddd-9e53-fbcee9011a41";
        int port = ReserveLoopbackPort();
        var policy = new MqttBusAuthorizationPolicy(new[] {
            new MqttBusCredentialBinding("wea-host", MqttBusPrincipalKind.Host, "fixture-host", "fixture-host-password"),
            new MqttBusCredentialBinding(deviceId, MqttBusPrincipalKind.Device, "fixture-device", "fixture-device-password") }, deviceId);
        await using var broker = new LoopbackMqttBrokerHost(port, policy);
        await broker.StartAsync();
        await using var connection = new MqttBusinessBusConnection("fixture-host-client", port, credentials: new MqttBusClientCredentials("wea-host", "fixture-host", "fixture-host-password"));
        await connection.StartAsync();
        await WaitUntilAsync(() => connection.Status.State == MqttBusConnectionState.Connected, TimeSpan.FromSeconds(5));
        var sender = new MqttSyntheticClipboardSender(connection, Guid.Parse(deviceId)) { Enabled = true };
        IDisposable? reverseOffer = null;
        int reverseAccepted = 0;
        Console.WriteLine(port);
        while (true)
        {
            var command = await Console.In.ReadLineAsync();
            if (command is null || command == "stop") { reverseOffer?.Dispose(); return 0; }
            if (command == "reverse-arm")
            {
                reverseOffer?.Dispose();
                reverseAccepted = 0;
                bool wrongPeerRejected = false;
                try
                {
                    using var wrong = await broker.OfferReverseTextAsync(connection, Guid.Parse(deviceId),
                        (_, _) => throw new Exception("Wrong peer callback ran."), expectedPeer: Guid.Empty);
                }
                catch (InvalidOperationException) { wrongPeerRejected = true; }
                if (!wrongPeerRejected) throw new Exception("Wrong clipboard peer was offered a grant.");
                reverseOffer = await broker.OfferReverseTextAsync(connection, Guid.Parse(deviceId), (_, text) =>
                {
                    if (text != "hello 世界 🙂\nsecond line") return Task.FromResult(false);
                    Interlocked.Increment(ref reverseAccepted);
                    return Task.FromResult(true);
                });
                Console.WriteLine("armed");
                continue;
            }
            if (command == "reverse-count") { Console.WriteLine(Volatile.Read(ref reverseAccepted)); continue; }
            if (command == "send") await sender.SendAsync();
            else if (command == "png") await sender.SendPngAsync();
            else if (command == "ordinary") await connection.PublishClipboardNowAsync($"wea/clipboard/{deviceId}/to-device/text", Encoding.UTF8.GetBytes("WEA-CLIP-TEXT-1\nfixture"), () => true);
            else return 2;
            Console.WriteLine("sent");
        }
    }

    static async Task RunClipboardSenderChecksAsync()
    {
        int port = ReserveLoopbackPort();
        Guid id = Guid.NewGuid();
        string hostPassword = Guid.NewGuid().ToString("N"), devicePassword = Guid.NewGuid().ToString("N");
        var policy = new MqttBusAuthorizationPolicy(new[] {
            new MqttBusCredentialBinding("wea-host", MqttBusPrincipalKind.Host, "host-user", hostPassword),
            new MqttBusCredentialBinding(id.ToString("D"), MqttBusPrincipalKind.Device, "device-user", devicePassword) }, id.ToString("D"));
        await using var broker = new LoopbackMqttBrokerHost(port, policy);
        await broker.StartAsync();
        using var phone = new MqttFactory().CreateMqttClient();
        var received = new TaskCompletionSource<MqttApplicationMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        phone.ApplicationMessageReceivedAsync += args => { received.TrySetResult(args.ApplicationMessage); return Task.CompletedTask; };
        await phone.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithClientId("clipboard-phone").WithProtocolVersion(MqttProtocolVersion.V500).WithCredentials("device-user", devicePassword).Build());
        string topic = $"wea/clipboard/{id:D}/to-device/text";
        var sub = await phone.SubscribeAsync(new MqttClientSubscribeOptionsBuilder().WithTopicFilter(topic, MqttQualityOfServiceLevel.AtLeastOnce).Build());
        Check(sub.Items.Single().ResultCode == MqttClientSubscribeResultCode.GrantedQoS1, "synthetic clipboard phone subscription granted");
        await using var connection = new MqttBusinessBusConnection("clipboard-host", port, credentials: new MqttBusClientCredentials("wea-host", "host-user", hostPassword));
        await connection.StartAsync();
        await WaitUntilAsync(() => connection.Status.State == MqttBusConnectionState.Connected, TimeSpan.FromSeconds(5));
        var sender = new MqttSyntheticClipboardSender(connection, id) { Enabled = true };
        await sender.SendAsync();
        var message = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(Encoding.UTF8.GetString(message.PayloadSegment.AsSpan()) == "{\"type\":\"synthetic-clipboard-text\",\"version\":1,\"text\":\"WEA synthetic clipboard\"}" &&
            message.UserProperties.Single(p => p.Name == "wea-source-device-id").Value == "wea-host" &&
            message.UserProperties.Single(p => p.Name == "wea-message-id").Value.Length == 32 &&
            long.TryParse(message.UserProperties.Single(p => p.Name == "wea-expires-at-utc-ms").Value, out var expiry) && expiry > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() && !message.Retain,
            "product sender and authenticated broker emit fixed payload with matching source, ID and expiry metadata");
        var directReceived = new TaskCompletionSource<MqttApplicationMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        phone.ApplicationMessageReceivedAsync += args => { directReceived.TrySetResult(args.ApplicationMessage); return Task.CompletedTask; };
        bool hasSubscriber = await connection.PublishClipboardNowAsync(topic, Encoding.UTF8.GetBytes("WEA-CLIP-TEXT-1\nfixture"), () => true);
        var direct = await directReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(hasSubscriber && Encoding.UTF8.GetString(direct.PayloadSegment.AsSpan()) == "WEA-CLIP-TEXT-1\nfixture", "direct clipboard publish reaches authorized phone without managed queue");
        string pngTopic = $"wea/clipboard/{id:D}/to-device/png";
        var pngSub = await phone.SubscribeAsync(new MqttClientSubscribeOptionsBuilder().WithTopicFilter(pngTopic, MqttQualityOfServiceLevel.AtLeastOnce).Build());
        Check(pngSub.Items.Single().ResultCode == MqttClientSubscribeResultCode.GrantedQoS1, "PNG subscriber granted");
        var pngReceived = new TaskCompletionSource<MqttApplicationMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        phone.ApplicationMessageReceivedAsync += args => { if (args.ApplicationMessage.Topic == pngTopic) pngReceived.TrySetResult(args.ApplicationMessage); return Task.CompletedTask; };
        byte[] large = new byte[16 * 1024 * 1024]; new Random(12345).NextBytes(large);
        bool pngMatched = await connection.PublishClipboardNowAsync(pngTopic, large, () => true);
        var largeMessage = await pngReceived.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Check(pngMatched && largeMessage.PayloadSegment.AsSpan().SequenceEqual(large), "16 MiB authenticated PNG topic payload traverses broker intact");
        bool pngOversize = false, textOversize = false, genericOversize = false;
        try { await connection.PublishClipboardNowAsync(pngTopic, new byte[large.Length + 1], () => true); } catch (ArgumentException) { pngOversize = true; }
        try { await connection.PublishClipboardNowAsync(topic, new byte[1024 * 1024 + 1], () => true); } catch (ArgumentException) { textOversize = true; }
        try { await connection.PublishAsync($"wea/devices/{id:D}/commands", new byte[1024 * 1024 + 1]); } catch (ArgumentOutOfRangeException) { genericOversize = true; }
        Check(pngOversize && textOversize && genericOversize, "PNG ceiling and original text/general message bounds");
        bool deniedCurrent = false;
        try { await connection.PublishClipboardNowAsync(topic, new byte[] { 1 }, () => false); } catch (InvalidOperationException) { deniedCurrent = true; }
        Check(deniedCurrent, "direct clipboard publish rejects a changed selection before sending");
        await phone.DisconnectAsync();
        var noSubscriber = await connection.PublishClipboardNowAsync(topic, Encoding.UTF8.GetBytes("WEA-CLIP-TEXT-1\nfixture"), () => true);
        Check(!noSubscriber, "broker no-matching-subscribers is reported separately from delivery");
    }

    static void RunDeliveryPolicyChecks()
    {
        var deduplicator = new MqttBusMessageDeduplicator();
        var now = DateTimeOffset.UtcNow;
        var deadline = now.AddSeconds(10);
        Check(deduplicator.TryAccept("device-a", "duplicate", deadline, now), "first message ID is accepted in its device scope");
        Check(!deduplicator.TryAccept("device-a", "duplicate", deadline, now), "same message ID is suppressed while valid for one device");
        Check(deduplicator.TryAccept("device-b", "duplicate", deadline, now), "same business message ID remains independent across device scopes");
        Check(!deduplicator.TryAccept("device-a", "expired", now.AddTicks(-1), now), "expired message is rejected by the delivery window");
        var boundedDeduplicator = new MqttBusMessageDeduplicator();
        bool filledDedupeWindow = true;
        for (int index = 0; index < 4096; index++) filledDedupeWindow &= boundedDeduplicator.TryAccept("device-a", "bounded-" + index, deadline, now);
        Check(filledDedupeWindow, "bounded dedupe window accepts its configured capacity");
        Check(!boundedDeduplicator.TryAccept("device-a", "overflow", deadline, now) && !boundedDeduplicator.TryAccept("device-a", "bounded-0", deadline, now), "full dedupe cache drops new messages without evicting live duplicate protection");

        var message = new MqttApplicationMessageBuilder().WithTopic("wea/synthetic/test").WithMessageExpiryInterval(10)
            .WithUserProperty("wea-message-id", "metadata-probe")
            .WithUserProperty("wea-expires-at-utc-ms", deadline.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)).Build();
        Check(MqttBusinessBusConnection.TryReadMessageMetadata(message, now, out var id, out var expiry) && id == "metadata-probe" && expiry <= deadline.AddMilliseconds(1), "strict product metadata preserves bounded identity and absolute deadline");
        var legacy = new MqttApplicationMessageBuilder().WithTopic("wea/synthetic/test").WithMessageExpiryInterval(10).Build();
        Check(!MqttBusinessBusConnection.TryReadMessageMetadata(legacy, now, out _, out _) && MqttBusinessBusConnection.TryReadMessageMetadata(legacy, now, allowLegacySyntheticMessages: true, out _, out var legacyExpiry) && legacyExpiry <= now.AddSeconds(10), "legacy metadata fallback is rejected by default and bounded in explicit synthetic mode");
        var missingId = new MqttApplicationMessageBuilder().WithTopic("wea/synthetic/test").WithMessageExpiryInterval(10)
            .WithUserProperty("wea-expires-at-utc-ms", deadline.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)).Build();
        Check(!MqttBusinessBusConnection.TryReadMessageMetadata(missingId, now, out _, out _), "strict product mode rejects a missing message ID");
        var missingDeadline = new MqttApplicationMessageBuilder().WithTopic("wea/synthetic/test").WithMessageExpiryInterval(10)
            .WithUserProperty("wea-message-id", "metadata-missing-deadline").Build();
        Check(!MqttBusinessBusConnection.TryReadMessageMetadata(missingDeadline, now, out _, out _), "strict product mode rejects a missing absolute deadline");
        var duplicateId = new MqttApplicationMessageBuilder().WithTopic("wea/synthetic/test").WithMessageExpiryInterval(10)
            .WithUserProperty("wea-message-id", "metadata-duplicate-a")
            .WithUserProperty("wea-message-id", "metadata-duplicate-b")
            .WithUserProperty("wea-expires-at-utc-ms", deadline.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)).Build();
        Check(!MqttBusinessBusConnection.TryReadMessageMetadata(duplicateId, now, out _, out _), "strict product mode rejects duplicate message IDs");
        var duplicateDeadline = new MqttApplicationMessageBuilder().WithTopic("wea/synthetic/test").WithMessageExpiryInterval(10)
            .WithUserProperty("wea-message-id", "metadata-duplicate-deadline")
            .WithUserProperty("wea-expires-at-utc-ms", deadline.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture))
            .WithUserProperty("wea-expires-at-utc-ms", deadline.AddSeconds(1).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)).Build();
        Check(!MqttBusinessBusConnection.TryReadMessageMetadata(duplicateDeadline, now, out _, out _), "strict product mode rejects duplicate absolute deadlines");
        var skewed = new MqttApplicationMessageBuilder().WithTopic("wea/synthetic/test").WithMessageExpiryInterval(10)
            .WithUserProperty("wea-message-id", "metadata-skew")
            .WithUserProperty("wea-expires-at-utc-ms", now.AddMinutes(2).AddSeconds(5).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)).Build();
        Check(MqttBusinessBusConnection.TryReadMessageMetadata(skewed, now, out _, out _), "strict product mode allows at most five seconds of future clock skew");
        var excessiveSkew = new MqttApplicationMessageBuilder().WithTopic("wea/synthetic/test").WithMessageExpiryInterval(10)
            .WithUserProperty("wea-message-id", "metadata-skew-invalid")
            .WithUserProperty("wea-expires-at-utc-ms", now.AddMinutes(2).AddSeconds(6).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)).Build();
        Check(!MqttBusinessBusConnection.TryReadMessageMetadata(excessiveSkew, now, out _, out _), "strict product mode rejects deadlines beyond the two-minute limit plus five-second skew");
        var expired = new MqttApplicationMessageBuilder().WithTopic("wea/synthetic/test").WithMessageExpiryInterval(10)
            .WithUserProperty("wea-message-id", "metadata-expired")
            .WithUserProperty("wea-expires-at-utc-ms", now.AddMilliseconds(-1).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)).Build();
        Check(!MqttBusinessBusConnection.TryReadMessageMetadata(expired, now, out _, out _), "absolute deadline overrides a still-live broker expiry interval");
        bool expiredExecutionRejected = false;
        try { new MqttBusMessage("wea/synthetic/test", Array.Empty<byte>(), null, null, "expired", now.AddTicks(-1)).ThrowIfExpired(); }
        catch (TimeoutException) { expiredExecutionRejected = true; }
        Check(expiredExecutionRejected, "business handlers can recheck a request deadline immediately before side effects");
    }

    static async Task RunCleanupFailureChecksAsync()
    {
        var attempts = new List<string>();
        var clientStopError = new IOException("client stop sentinel");
        var brokerDisposeError = new IOException("broker dispose sentinel");
        bool clientReleased = false;
        bool brokerReleased = false;
        var clientResult = await MqttBusResourceCleanup.StopAndDisposeAsync("client",
            () => { attempts.Add("client-stop"); return Task.FromException(clientStopError); },
            () => { attempts.Add("client-dispose"); clientReleased = true; return Task.CompletedTask; }, () => clientReleased);
        var brokerResult = await MqttBusResourceCleanup.StopAndDisposeAsync("broker",
            () => { attempts.Add("broker-stop"); return Task.CompletedTask; },
            () => { attempts.Add("broker-dispose"); return Task.FromException(brokerDisposeError); }, () => brokerReleased);
        Check(attempts.SequenceEqual(new[] { "client-stop", "client-dispose", "broker-stop", "broker-dispose" }), "client and broker cleanup stages are attempted independently after exceptions");
        Check(clientResult.Failures.Count == 1 && ReferenceEquals(clientResult.Failures[0].InnerException, clientStopError) && clientResult.ResourceReleased, "a stop exception remains reportable while successful disposal confirms release");
        Check(brokerResult.Failures.Count == 1 && ReferenceEquals(brokerResult.Failures[0].InnerException, brokerDisposeError) && !brokerResult.ResourceReleased, "failed disposal retains the unresolved resource for retry");
    }

    static async Task RunAuthorizationPolicyChecksAsync()
    {
        RunClipboardAuthorizationChecks();
        var policy = new TestAuthorizationPolicy();
        int port = ReserveLoopbackPort();
        await using var broker = new LoopbackMqttBrokerHost(port, policy.Authorization);
        await broker.StartAsync();

        using var anonymous = new MqttFactory().CreateMqttClient();
        bool anonymousRejected = await IsExplicitNotAuthorizedAsync(() => anonymous.ConnectAsync(new MqttClientOptionsBuilder()
            .WithTcpServer("127.0.0.1", port).WithClientId("unauthenticated-client")
            .WithProtocolVersion(MqttProtocolVersion.V500).Build()));
        Check(anonymousRejected, "authenticated broker mode denies anonymous connections");

        using var invalidCredentials = new MqttFactory().CreateMqttClient();
        bool badCredentialsRejected = await IsExplicitNotAuthorizedAsync(() => invalidCredentials.ConnectAsync(new MqttClientOptionsBuilder()
            .WithTcpServer("127.0.0.1", port).WithClientId("device-b-client")
            .WithProtocolVersion(MqttProtocolVersion.V500).WithCredentials("device-b-user", Guid.NewGuid().ToString("N"))
            .Build()));
        Check(badCredentialsRejected, "authenticated broker mode denies invalid credentials");

        var commandArrived = new TaskCompletionSource<(string ResponseTopic, string CorrelationId)>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deviceB = new MqttFactory().CreateMqttClient();
        deviceB.ApplicationMessageReceivedAsync += args =>
        {
            var message = args.ApplicationMessage;
            if (message.Topic == "wea/devices/device-b/commands" && message.ResponseTopic is { } responseTopic &&
                message.CorrelationData is { Length: > 0 } data)
                commandArrived.TrySetResult((responseTopic, Encoding.UTF8.GetString(data)));
            return Task.CompletedTask;
        };
        await deviceB.ConnectAsync(new MqttClientOptionsBuilder()
            .WithTcpServer("127.0.0.1", port).WithClientId("untrusted-device-client-id")
            .WithProtocolVersion(MqttProtocolVersion.V500).WithCredentials("device-b-user", policy.DeviceBPassword)
            .Build());
        Check(!(await broker.GetConnectedClientsAsync()).Any(client => client.SubscribedTopics.Contains("wea/devices/device-b/commands")),
            "connected phone without command subscription is not ready");
        var ownTopicSubscription = await deviceB.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter("wea/devices/device-b/commands", MqttQualityOfServiceLevel.AtLeastOnce).Build());
        Check(ownTopicSubscription.Items.Single().ResultCode == MqttClientSubscribeResultCode.GrantedQoS1, "authenticated device can subscribe to its own command topic");
        var crossDeviceSubscription = await deviceB.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter("wea/devices/device-a/commands", MqttQualityOfServiceLevel.AtLeastOnce).Build());
        Check(crossDeviceSubscription.Items.Single().ResultCode == MqttClientSubscribeResultCode.NotAuthorized, "authenticated device cannot subscribe to another device command topic");
        var broadSubscription = await deviceB.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter("wea/devices/+/notifications", MqttQualityOfServiceLevel.AtLeastOnce).Build());
        Check(broadSubscription.Items.Single().ResultCode == MqttClientSubscribeResultCode.NotAuthorized, "authenticated device cannot use a broad wildcard subscription");

        await WaitForBrokerSubscriptionAsync(broker, "untrusted-device-client-id", "wea/devices/device-b/commands", TimeSpan.FromSeconds(5));
        Check(!(await broker.GetConnectedClientsAsync()).Any(client => client.SubscribedTopics.Contains("wea/devices/device-a/commands")),
            "broker readiness excludes refused command subscriptions");

        await using var service = new MqttBusinessBusConnection("untrusted-service-client-id", port,
            credentials: new MqttBusClientCredentials("wea-host", "service-user", policy.ServicePassword));
        await service.StartAsync();
        await WaitUntilAsync(() => service.Status.State == MqttBusConnectionState.Connected, TimeSpan.FromSeconds(5));
        var eventSeen = new TaskCompletionSource<MqttBusMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        await service.SubscribeAsync("wea/devices/device-b/notifications", (message, _) =>
        {
            eventSeen.TrySetResult(message);
            return Task.CompletedTask;
        });
        await WaitForBrokerSubscriptionAsync(broker, service.ClientId, "wea/devices/device-b/notifications", TimeSpan.FromSeconds(5));
        Check(true, "authenticated WEA notification subscription is broker-confirmed before publish");

        DateTimeOffset expiry = DateTimeOffset.UtcNow.AddSeconds(15);
        var allowedPublish = await deviceB.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic("wea/devices/device-b/notifications").WithPayload(new byte[] { 0x7B, 0x7D })
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).WithMessageExpiryInterval(15)
            .WithUserProperty("wea-source-device-id", "device-a")
            .WithUserProperty("wea-message-id", "auth-test-1")
            .WithUserProperty("wea-expires-at-utc-ms", expiry.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)).Build());
        Check(allowedPublish.IsSuccess, "authenticated device can publish to its own notification topic");
        var received = await eventSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(received.SourceDeviceId == "device-b" && received.MessageId == "auth-test-1", "broker overwrites a forged source marker with the credential-bound session identity");

        using var deviceA = new MqttFactory().CreateMqttClient();
        await deviceA.ConnectAsync(new MqttClientOptionsBuilder()
            .WithTcpServer("127.0.0.1", port).WithClientId("another-arbitrary-client-id")
            .WithProtocolVersion(MqttProtocolVersion.V500).WithCredentials("device-a-user", policy.DeviceAPassword)
            .Build());
        var deniedPublish = await deviceB.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic("wea/devices/device-a/notifications").WithPayload(new byte[] { 0x7B, 0x7D })
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
        Check(deniedPublish.ReasonCode == MqttClientPublishReasonCode.NotAuthorized, "authenticated device cannot publish to another device notification topic");

        string correlation = Guid.NewGuid().ToString("N");
        Task<MqttBusMessage> pendingRequest = service.RequestAsyncWithCorrelationForTestsAsync(
            "wea/devices/device-b/commands", Encoding.UTF8.GetBytes("{\"kind\":\"synthetic\"}"), TimeSpan.FromSeconds(5),
            "device-b", correlation);
        var request = await commandArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(request.ResponseTopic == $"wea/bus/replies/wea-host/{correlation}" && request.CorrelationId == correlation,
            "authenticated request response routing is bound to the host credential identity");
        DateTimeOffset replyExpiry = DateTimeOffset.UtcNow.AddSeconds(5);
        var crossDeviceReply = await deviceA.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic(request.ResponseTopic).WithPayload(new byte[] { 0x7B, 0x7D })
            .WithCorrelationData(Encoding.UTF8.GetBytes(correlation)).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithMessageExpiryInterval(5).WithUserProperty("wea-message-id", "cross-device-response")
            .WithUserProperty("wea-expires-at-utc-ms", replyExpiry.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)).Build());
        Check(crossDeviceReply.IsSuccess, "authorized device can answer a host request on the host reply route");
        bool wrongResponseRejected = false;
        try { await pendingRequest; }
        catch (UnauthorizedAccessException) { wrongResponseRejected = true; }
        Check(wrongResponseRejected, "request result rejects a validly authenticated response from the wrong device");

        // Device-origin command/reply round-trip through the production broker ACL.
        string controlId=Guid.NewGuid().ToString("N"), controlTopic="wea/devices/device-b/desktop-control";
        string controlReply=$"wea/bus/replies/device-b/{controlId}";
        int controlCalls=0;
        var controlSeen=new TaskCompletionSource<MqttApplicationMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        deviceB.ApplicationMessageReceivedAsync += args => {
            if(args.ApplicationMessage.Topic==controlReply) controlSeen.TrySetResult(args.ApplicationMessage);
            return Task.CompletedTask;
        };
        var controlSubscription=await deviceB.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter("wea/bus/replies/device-b/+",MqttQualityOfServiceLevel.AtLeastOnce).Build());
        Check(controlSubscription.Items.Single().ResultCode==MqttClientSubscribeResultCode.GrantedQoS1,"phone can receive its own control response");
        await service.SubscribeAsync(controlTopic,async (message,ct)=>{
            Check(message.SourceDeviceId=="device-b" && message.CorrelationId==controlId &&
                Encoding.UTF8.GetString(message.Payload)=="audio-off","control request credential source, action and correlation verified");
            Interlocked.Increment(ref controlCalls);
            await service.ReplyAsync(message,Encoding.UTF8.GetBytes("confirmed"),ct);
        });
        await WaitForBrokerSubscriptionAsync(broker,service.ClientId,controlTopic,TimeSpan.FromSeconds(5));
        MqttApplicationMessage Control(string topic,string reply,bool retain=false)=>new MqttApplicationMessageBuilder()
            .WithTopic(topic).WithPayload("audio-off").WithResponseTopic(reply)
            .WithCorrelationData(Encoding.UTF8.GetBytes(controlId)).WithRetainFlag(retain)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).WithMessageExpiryInterval(9)
            .WithUserProperty("wea-message-id",controlId)
            .WithUserProperty("wea-expires-at-utc-ms",DateTimeOffset.UtcNow.AddSeconds(9).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)).Build();
        Check((await deviceA.PublishAsync(Control(controlTopic,controlReply))).ReasonCode==MqttClientPublishReasonCode.NotAuthorized,"other device cannot control device-b windows or audio");
        Check((await deviceB.PublishAsync(Control(controlTopic,$"wea/bus/replies/device-a/{controlId}"))).ReasonCode==MqttClientPublishReasonCode.NotAuthorized,"control reply cannot be redirected");
        Check((await deviceB.PublishAsync(Control(controlTopic,controlReply,true))).ReasonCode==MqttClientPublishReasonCode.NotAuthorized,"retained desktop control rejected");
        Check((await deviceB.PublishAsync(Control(controlTopic,controlReply))).IsSuccess,"own exact desktop control request admitted");
        var confirmed=await controlSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(Encoding.UTF8.GetString(confirmed.PayloadSegment.AsSpan())=="confirmed" &&
            Encoding.UTF8.GetString(confirmed.CorrelationData)==controlId &&
            confirmed.UserProperties.Any(p=>p.Name=="wea-source-device-id" && p.Value=="wea-host"),"phone receives credential-bound real host reply");
        await deviceB.PublishAsync(Control(controlTopic,controlReply));
        await Task.Delay(150);
        Check(controlCalls==1,"duplicate desktop control is not executed twice");
        await deviceA.DisconnectAsync();
        await deviceB.DisconnectAsync();
    }

    static void RunClipboardAuthorizationChecks()
    {
        var bindings = new[] {
            new MqttBusCredentialBinding("host", MqttBusPrincipalKind.Host, "host-user", "dummy-host-password"),
            new MqttBusCredentialBinding("device-a", MqttBusPrincipalKind.Device, "device-a-user", "dummy-a-password"),
            new MqttBusCredentialBinding("device-b", MqttBusPrincipalKind.Device, "device-b-user", "dummy-b-password") };
        var disabled = new MqttBusAuthorizationPolicy(bindings);
        var enabled = new MqttBusAuthorizationPolicy(bindings, "device-a");
        var host = new MqttBusPrincipal("host", MqttBusPrincipalKind.Host);
        var deviceA = new MqttBusPrincipal("device-a", MqttBusPrincipalKind.Device);
        var deviceB = new MqttBusPrincipal("device-b", MqttBusPrincipalKind.Device);
        const string text = "wea/clipboard/device-a/to-device/text";
        const string png = "wea/clipboard/device-a/to-device/png";
        Check(!disabled.CanPublish(host, new(text, null, null)) && !disabled.CanSubscribe(deviceA, text), "clipboard access is disabled by default");
        Check(enabled.CanPublish(host, new(text, null, null)) && enabled.CanPublish(host, new(png, null, null)), "host may publish text and png to selected device");
        Check(enabled.CanSubscribe(deviceA, text) && enabled.CanSubscribe(deviceA, png), "selected device may subscribe to exact clipboard topics");
        Check(!enabled.CanPublish(deviceA, new(text, null, null)) && !enabled.CanSubscribe(host, text), "clipboard reverse direction is denied");
        Check(!enabled.CanPublish(host, new("wea/clipboard/device-b/to-device/text", null, null)) && !enabled.CanSubscribe(deviceB, text), "other device is denied");
        Check(!enabled.CanSubscribe(deviceA, "wea/clipboard/device-a/to-device/+") && !enabled.CanSubscribe(deviceA, "wea/clipboard/#"), "clipboard wildcard subscriptions are denied");
        Check(!enabled.CanPublish(host, new(text, null, null, true)) && !enabled.CanPublish(host, new(text, "reply", "id")), "retained and reply clipboard messages are denied");
        Check(enabled.CanPublish(host, new("wea/devices/device-a/commands", null, null)) && enabled.CanSubscribe(deviceA, "wea/devices/device-a/commands") && enabled.CanPublish(deviceA, new("wea/devices/device-a/notifications", null, null)) && enabled.CanSubscribe(host, "wea/devices/device-a/notifications"), "existing command and notification permissions remain available");
        var evidence = new ClipboardSubscriptionEvidence();
        var oldItems = new System.Collections.Hashtable(); var newItems = new System.Collections.Hashtable();
        evidence.Connected("same-client", "endpoint-old", oldItems, deviceA);
        evidence.Prepare("same-client", oldItems, text, enabled.ClipboardGeneration);
        enabled.SetClipboardDevice(null); enabled.SetClipboardDevice("device-a");
        evidence.Subscription("same-client", oldItems, text, true);
        Check(evidence.Find("same-client", "endpoint-old", oldItems, "device-a", text, enabled) is null, "subscription admitted before revoke cannot become current after re-enable");
        evidence.Connected("same-client", "endpoint-new", newItems, deviceA);
        evidence.Prepare("same-client", newItems, text, enabled.ClipboardGeneration);
        evidence.Subscription("same-client", newItems, text, true);
        evidence.Disconnected("same-client", oldItems);
        Check(evidence.Find("same-client", "endpoint-new", newItems, "device-a", text, enabled) is not null && evidence.Find("same-client", "endpoint-old", newItems, "device-a", text, enabled) is null, "late old disconnect cannot erase or impersonate new connection");
        evidence.Connected("same-client", "endpoint-third", newItems, deviceA);
        Check(evidence.Find("same-client", "endpoint-third", newItems, "device-a", text, enabled) is null, "reused session object is rejected");
        var overlap = new System.Collections.Hashtable();
        evidence.Connected("overlap", "endpoint-overlap", overlap, deviceA);
        evidence.Prepare("overlap", overlap, text, enabled.ClipboardGeneration);
        evidence.Prepare("overlap", overlap, text, enabled.ClipboardGeneration);
        evidence.Subscription("overlap", overlap, text, true);
        Check(evidence.Find("overlap", "endpoint-overlap", overlap, "device-a", text, enabled) is null, "overlapping subscriptions with ambiguous completion are rejected");
    }

    static async Task<bool> IsExplicitNotAuthorizedAsync(Func<Task<MqttClientConnectResult>> connect)
    {
        try { return (await connect()).ResultCode == MqttClientConnectResultCode.NotAuthorized; }
        catch (MQTTnet.Adapter.MqttConnectingFailedException error)
        {
            return error.ResultCode == MqttClientConnectResultCode.NotAuthorized;
        }
    }

    static async Task<int> RunPhoneHostAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var cancellationToken = timeout.Token;
            await using var broker = new LoopbackMqttBrokerHost(MqttPortDefaults.WindowsPort);
            Check(broker.BoundAddress.Equals(IPAddress.Loopback), "phone test broker remains IPv4 loopback-only");
            Check(broker.BoundIPv6Address.Equals(IPAddress.IPv6Loopback), "phone test broker remains IPv6 loopback-only");
            await broker.StartAsync(cancellationToken);

            await using var serviceBus = new MqttBusinessBusConnection("wea-synthetic-service", MqttPortDefaults.WindowsPort, allowLegacySyntheticMessages: true);
            await serviceBus.StartAsync(cancellationToken);
            await WaitUntilAsync(() => serviceBus.Status.State == MqttBusConnectionState.Connected, TimeSpan.FromSeconds(10));

            var androidReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var androidReconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var restartFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int readyRequests = 0;
            int jsonEchoes = 0;
            int binaryEchoes = 0;
            await serviceBus.SubscribeAsync("wea/synthetic/android/ready", async (request, token) =>
            {
                await serviceBus.ReplyAsync(request, Encoding.UTF8.GetBytes("{\"ready\":true}"), token);
                if (Interlocked.Increment(ref readyRequests) == 1) androidReady.TrySetResult();
                else androidReconnected.TrySetResult();
            }, cancellationToken);
            await serviceBus.SubscribeAsync("wea/synthetic/windows/echo", async (request, token) =>
            {
                if (request.Payload.Length > 0 && request.Payload[0] == (byte)'{')
                {
                    using var json = JsonDocument.Parse(request.Payload);
                    if (json.RootElement.GetProperty("kind").GetString() != "synthetic-json") throw new InvalidDataException("Unexpected synthetic JSON request.");
                    Interlocked.Increment(ref jsonEchoes);
                }
                else if (request.Payload.SequenceEqual(new byte[] { 0x10, 0x20, 0x30, 0x40 }))
                {
                    Interlocked.Increment(ref binaryEchoes);
                }
                else throw new InvalidDataException("Unexpected synthetic binary request.");
                await serviceBus.ReplyAsync(request, request.Payload, token);
            }, cancellationToken);
            await serviceBus.SubscribeAsync("wea/synthetic/android/restart", async (request, token) =>
            {
                using var json = JsonDocument.Parse(request.Payload);
                if (!json.RootElement.TryGetProperty("restart", out var restart) || restart.ValueKind != JsonValueKind.True) throw new InvalidDataException("Unexpected synthetic restart request.");
                await serviceBus.ReplyAsync(request, Encoding.UTF8.GetBytes("{\"restart\":\"accepted\"}"), token);
                _ = RestartBrokerAsync(token);
            }, cancellationToken);

            async Task RestartBrokerAsync(CancellationToken token)
            {
                try
                {
                    // Let Android receive the correlated response before interrupting the broker.
                    await Task.Delay(TimeSpan.FromMilliseconds(350), token);
                    await broker.StopAsync(token);
                    await WaitUntilAsync(() => serviceBus.Status.State == MqttBusConnectionState.Reconnecting, TimeSpan.FromSeconds(8));
                    await broker.StartAsync(token);
                    await WaitUntilAsync(() => serviceBus.Status.State == MqttBusConnectionState.Connected, TimeSpan.FromSeconds(15));
                    await androidReconnected.Task.WaitAsync(TimeSpan.FromSeconds(25), token);
                    restartFinished.TrySetResult();
                }
                catch (Exception error) { restartFinished.TrySetException(error); }
            }


            Console.WriteLine($"READY: loopback-only MQTT test host on 127.0.0.1:{broker.Port}; synthetic payloads only; client readiness requires correlated traffic");
            await androidReady.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);

            var clientIds = await WaitForConnectedClientIdsAsync(broker, TimeSpan.FromSeconds(5), cancellationToken);
            Check(clientIds.Count == 2 && clientIds.Contains("wea-synthetic-service") && clientIds.Contains("wea-synthetic-android"), "one service connection and one Android client connection after transient MQTTX publishers disconnect");

            bool commandTimedOutWithoutPeerReply = false;
            try
            {
                await serviceBus.RequestAsync(
                    "wea/synthetic/android/no-peer-command",
                    Encoding.UTF8.GetBytes("{\"kind\":\"synthetic-command\"}"),
                    TimeSpan.FromSeconds(1), cancellationToken);
            }
            catch (TimeoutException) { commandTimedOutWithoutPeerReply = true; }
            Check(commandTimedOutWithoutPeerReply, "Android command request times out when the independent peer does not reply");

            var commandReply = await serviceBus.RequestAsync(
                "wea/synthetic/android/command",
                Encoding.UTF8.GetBytes("{\"kind\":\"synthetic-command\"}"),
                TimeSpan.FromSeconds(15), cancellationToken);
            Check(Encoding.UTF8.GetString(commandReply.Payload) == "{\"handler\":\"android\",\"ok\":true}", "Windows request receives Android reply with MQTT 5 correlation");

            await WaitUntilAsync(() => Volatile.Read(ref jsonEchoes) == 1 && Volatile.Read(ref binaryEchoes) == 1, TimeSpan.FromSeconds(30));
            await restartFinished.Task.WaitAsync(TimeSpan.FromSeconds(35), cancellationToken);
            await WaitUntilAsync(() => Volatile.Read(ref jsonEchoes) == 2 && Volatile.Read(ref binaryEchoes) == 2, TimeSpan.FromSeconds(30));

            var commandReplyAfterRestart = await serviceBus.RequestAsync(
                "wea/synthetic/android/command",
                Encoding.UTF8.GetBytes("{\"kind\":\"synthetic-command\"}"),
                TimeSpan.FromSeconds(15), cancellationToken);
            Check(Encoding.UTF8.GetString(commandReplyAfterRestart.Payload) == "{\"handler\":\"android\",\"ok\":true}", "Windows request receives Android reply after broker reconnect and resubscribe");
            var clientsAfterRestart = await WaitForConnectedClientIdsAsync(broker, TimeSpan.FromSeconds(5), cancellationToken);
            Check(clientsAfterRestart.Count == 2 && clientsAfterRestart.Contains("wea-synthetic-service") && clientsAfterRestart.Contains("wea-synthetic-android"), "both MQTT clients reconnect after broker restart and transient publishers disconnect");
            Console.WriteLine($"PASS: Android MQTT 5 synthetic bidirectional roundtrip; negative-timeout=passed; clients={clientIds.Count}->{clientsAfterRestart.Count}; JSON={jsonEchoes}; binary={binaryEchoes}; windows-request-reply=2; broker-restart=resubscribed");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"FAIL: Android MQTT host: {error.GetType().Name}: {error.Message}");
            return 1;
        }
    }

    static async Task<IReadOnlyList<string>> WaitForConnectedClientIdsAsync(LoopbackMqttBrokerHost broker, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        IReadOnlyList<string> clientIds = Array.Empty<string>();
        do
        {
            clientIds = (await broker.GetConnectedClientsAsync(cancellationToken)).Select(client => client.ClientId).ToArray();
            if (clientIds.Count == 2 && clientIds.Contains("wea-synthetic-service") && clientIds.Contains("wea-synthetic-android")) return clientIds;
            if (timer.Elapsed >= timeout) throw new TimeoutException($"Timed out waiting for only the expected synthetic clients; observed {clientIds.Count} client(s).");
            await Task.Delay(25, cancellationToken);
        } while (true);
    }

    static async Task WaitForBrokerSubscriptionsAsync(LoopbackMqttBrokerHost broker, string clientId, IReadOnlyCollection<string> expectedTopics, TimeSpan timeout)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            var clients = await broker.GetConnectedClientsAsync();
            var observed = clients.FirstOrDefault(client => client.ClientId == clientId);
            if (observed is not null && expectedTopics.All(observed.SubscribedTopics.Contains)) return;
            if (timer.Elapsed >= timeout) throw new TimeoutException($"Broker did not observe all expected subscriptions for {clientId}.");
            await Task.Delay(25);
        } while (true);
    }

    static async Task WaitForBrokerUnsubscriptionAsync(LoopbackMqttBrokerHost broker, string clientId, string removedTopic, TimeSpan timeout)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            var clients = await broker.GetConnectedClientsAsync();
            var observed = clients.FirstOrDefault(client => client.ClientId == clientId);
            if (observed is not null && !observed.SubscribedTopics.Contains(removedTopic)) return;
            if (timer.Elapsed >= timeout) throw new TimeoutException($"Broker did not observe removal of {removedTopic} for {clientId}.");
            await Task.Delay(25);
        } while (true);
    }

    static bool CanBind(IPAddress address, int port)
    {
        var listener = new TcpListener(address, port);
        try { listener.Start(); return true; }
        catch (SocketException) { return false; }
        finally { listener.Stop(); }
    }

    static async Task RunBrokerPortConflictAndRestartChecksAsync()
    {
        int port = ReserveLoopbackPort();
        var blocker = new TcpListener(IPAddress.Loopback, port);
        await using var broker = new LoopbackMqttBrokerHost(port);
        blocker.Start();
        Exception? startFailure = null;
        int reverseEnableCalls = 0;
        try
        {
            await broker.StartAndRunAfterBindAsync(_ =>
            {
                reverseEnableCalls++;
                return Task.CompletedTask;
            });
        }
        catch (Exception error) { startFailure = error; }
        bool conflictWasSafe = startFailure is not null && !broker.IsRunning && blocker.Server.IsBound && reverseEnableCalls == 0;
        if (broker.IsRunning) await broker.StopAsync();
        blocker.Stop();
        Check(conflictWasSafe, "port conflict leaves the existing listener untouched, skips post-bind mapping work, and keeps broker stopped");
        Check(CanBind(IPAddress.Loopback, port) && CanBind(IPAddress.IPv6Loopback, port), "failed partial startup releases both loopback endpoints");

        await broker.StartAndRunAfterBindAsync(_ =>
        {
            reverseEnableCalls++;
            Check(broker.IsRunning && CanConnect(IPAddress.Loopback, port) && CanConnect(IPAddress.IPv6Loopback, port), "post-bind mapping work runs only after both loopback listeners are reachable");
            return Task.CompletedTask;
        });
        Check(reverseEnableCalls == 1, "post-bind work runs once after a successful broker bind");
        Check(broker.IsRunning && CanConnect(IPAddress.Loopback, port) && CanConnect(IPAddress.IPv6Loopback, port), "broker starts after the conflicting listener is removed");
        await broker.StopAsync();
        await broker.StartAsync();
        Check(broker.IsRunning, "stopped broker can be started again");
        await broker.StopAsync();
        Check(!broker.IsRunning && CanBind(IPAddress.Loopback, port) && CanBind(IPAddress.IPv6Loopback, port), "repeated stop releases the port cleanly");
    }

    static bool CanConnect(IPAddress address, int port)
    {
        using var client = new TcpClient(address.AddressFamily);
        try { client.Connect(address, port); return true; }
        catch (SocketException) { return false; }
    }

    static int ReserveLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (!predicate())
        {
            if (timer.Elapsed >= timeout) throw new TimeoutException("Timed out waiting for the MQTT client state.");
            await Task.Delay(25);
        }
    }

    static async Task WaitForBrokerSubscriptionAsync(LoopbackMqttBrokerHost broker, string clientId, string topic, TimeSpan timeout)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (timer.Elapsed < timeout)
        {
            var clients = await broker.GetConnectedClientsAsync();
            var client = clients.SingleOrDefault(value => StringComparer.Ordinal.Equals(value.ClientId, clientId));
            if (client is not null && client.SubscribedTopics.Contains(topic, StringComparer.Ordinal)) return;
            await Task.Delay(50);
        }
        throw new TimeoutException("Broker did not confirm the authenticated WEA notification subscription.");
    }

    sealed class SyntheticGreetingHandler(MqttBusinessBusConnection bus)
    {
        private int received;
        public int Received => Volatile.Read(ref received);
        public Task StartAsync() => bus.SubscribeAsync("wea/synthetic/greeting", HandleAsync);

        private async Task HandleAsync(MqttBusMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref received);
            using var json = JsonDocument.Parse(request.Payload);
            string text = json.RootElement.GetProperty("text").GetString() ?? string.Empty;
            byte[] response = JsonSerializer.SerializeToUtf8Bytes(new { handler = "greeting", text });
            await bus.ReplyAsync(request, response, cancellationToken);
        }
    }

    sealed class SyntheticStateHandler(MqttBusinessBusConnection bus)
    {
        private int received;
        public int Received => Volatile.Read(ref received);
        public Task StartAsync() => bus.SubscribeAsync("wea/synthetic/state", HandleAsync);
        public Task<bool> StopAsync() => bus.UnsubscribeAsync("wea/synthetic/state", HandleAsync);

        private async Task HandleAsync(MqttBusMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref received);
            if (!request.Payload.SequenceEqual(new byte[] { 0x10, 0x20 })) throw new InvalidDataException("Unexpected synthetic state query.");
            await bus.ReplyAsync(request, new byte[] { 0xA1, 0xB2, 0xC3 }, cancellationToken);
        }
    }

    sealed class TestAuthorizationPolicy
    {
        public TestAuthorizationPolicy()
        {
            ServicePassword = Guid.NewGuid().ToString("N");
            DeviceAPassword = Guid.NewGuid().ToString("N");
            DeviceBPassword = Guid.NewGuid().ToString("N");
            Authorization = new MqttBusAuthorizationPolicy(new[]
            {
                new MqttBusCredentialBinding("wea-host", MqttBusPrincipalKind.Host, "service-user", ServicePassword),
                new MqttBusCredentialBinding("device-a", MqttBusPrincipalKind.Device, "device-a-user", DeviceAPassword),
                new MqttBusCredentialBinding("device-b", MqttBusPrincipalKind.Device, "device-b-user", DeviceBPassword)
            });
        }

        public MqttBusAuthorizationPolicy Authorization { get; }
        public string ServicePassword { get; }
        public string DeviceAPassword { get; }
        public string DeviceBPassword { get; }
    }
}
