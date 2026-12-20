using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Wea.MqttBus;

namespace Wea.App;

internal sealed class NotificationOutcomeUnknownException : Exception
{
    internal NotificationOutcomeUnknownException(string detail) : base("手机启停请求超时，结果未知；" + detail + "。状态仅是查询时的快照，原命令可能仍在执行；请等待并人工核验，不要重复启停。") { }
}

internal static class NotificationControlRequest
{
    // Check before and after async discovery. A queued click must not mutate
    // the device after its UI selection or authenticated session changes.
    internal static async Task RequireCurrentMutationTargetAsync(Func<bool> stillCurrent, Func<Task<bool>> confirmTransport)
    {
        if (!stillCurrent() || !await confirmTransport() || !stillCurrent())
            throw new OperationCanceledException();
    }

    internal static async Task<MqttNotificationControlProtocol.Status> ExecuteAsync(Guid device, MqttNotificationControlProtocol.Action action,
        Func<Guid, MqttNotificationControlProtocol.Action, Task<MqttNotificationControlProtocol.Status>> send,
        Func<Guid, Task<bool>> stillConfirmed)
    {
        try { return await send(device, action); }
        catch (TimeoutException) when (action != MqttNotificationControlProtocol.Action.Status)
        {
            string detail = "无法核验当前状态";
            try
            {
                if (await stillConfirmed(device))
                {
                    var observed = await send(device, MqttNotificationControlProtocol.Action.Status);
                    detail = "查询时转发" + (observed.ForwardingEnabled ? "已启用" : "已关闭") + "，订阅" + (observed.NotificationSubscriptionReady ? "就绪" : "未就绪");
                }
            }
            catch (Exception) { }
            throw new NotificationOutcomeUnknownException(detail);
        }
    }
}

internal sealed class NotificationDeviceOwnership
{
    internal Guid Owner { get; private set; }
    internal void RequireSelection(Guid id, bool active)
    {
        if (id == Guid.Empty) throw new InvalidOperationException("设备身份无效。");
        if (active && (Owner == Guid.Empty || Owner != id))
            throw new InvalidOperationException("通知桥仍由另一设备使用或归属未知；请先返回原设备停用。");
    }
    internal void Claim(Guid id) { RequireSelection(id, Owner != Guid.Empty); Owner = id; }
    internal Guid RequireOwner() => Owner != Guid.Empty ? Owner : throw new InvalidOperationException("无法确认通知桥资源所属设备；未发送停用请求。");
    internal void Release() => Owner = Guid.Empty;
}

/// <summary>Keeps the latest user action independent from periodic device status checks.</summary>
internal sealed class MqttNotificationControlFeedback
{
    internal string CurrentStatus { get; private set; } = "正在读取已登记设备…";
    internal string LastOperation { get; private set; } = "最近操作：尚无";

    internal void SetCurrentStatus(string message) => CurrentStatus = message ?? String.Empty;
    internal void SetLastOperation(string message) => LastOperation = message ?? String.Empty;
    internal void ResetForDevice() => LastOperation = "最近操作：当前设备尚无启停操作记录。";

    internal static string FormatFailure(Exception error)
    {
        var root = error?.GetBaseException();
        if (root is SocketException socket && socket.SocketErrorCode == SocketError.AddressAlreadyInUse)
            return "共享 MQTT 端口已被其他程序占用；WEA 没有抢占端口或终止占用进程。请到开发者选项查看诊断。";
        if (root is InvalidOperationException && root.Message.Contains("already in use by this application", StringComparison.OrdinalIgnoreCase))
            return "WEA 的共享 MQTT 会话已被另一业务占用；本通知功能没有停止其他业务。";
        return root?.Message ?? "未知错误";
    }
}

internal static class MqttNotificationControlProtocol
{
    private const int Version = 1;
    private const int MaximumPayloadBytes = 4096;
    private static readonly Regex ErrorCodePattern = new("^[a-z-]{0,64}$", RegexOptions.CultureInvariant);

    internal enum Action { Status, Enable, Disable }

    internal sealed record Status(
        bool ForwardingEnabled,
        bool NotificationAccessGranted,
        bool ListenerBound,
        bool MqttEnabled,
        bool MqttConnected,
        bool NotificationSubscriptionReady,
        string ErrorCode);

    internal static bool CanResumeForwarding(Status status) =>
        status is not null && status.ForwardingEnabled && status.NotificationAccessGranted &&
        status.ListenerBound && status.MqttEnabled && status.MqttConnected &&
        status.NotificationSubscriptionReady && String.IsNullOrEmpty(status.ErrorCode);

    internal static void EnsureEnabled(Status status)
    {
        if (status is null) throw new InvalidDataException("Android did not return a notification readiness state.");
        if (!status.MqttEnabled || !status.MqttConnected) throw new InvalidOperationException("Android MQTT is not enabled and Connected.");
        if (!status.NotificationAccessGranted) throw new InvalidOperationException("Android notification access has not been granted.");
        if (!status.ListenerBound) throw new InvalidOperationException("Android notification listener is not bound.");
        if (!status.ForwardingEnabled || !status.NotificationSubscriptionReady)
            throw new InvalidOperationException("Android forwarding and notification SUBACK are not both ready.");
        if (!String.IsNullOrEmpty(status.ErrorCode)) throw new InvalidOperationException("Android returned control error code " + status.ErrorCode + ".");
    }

    internal static void EnsureStopped(Status status)
    {
        if (status is null) throw new InvalidDataException("Android did not return a notification shutdown state.");
        if (status.ForwardingEnabled || status.NotificationSubscriptionReady)
            throw new InvalidOperationException("Android still reports notification forwarding or its Topic subscription as active.");
        if (!String.IsNullOrEmpty(status.ErrorCode)) throw new InvalidOperationException("Android returned control error code " + status.ErrorCode + ".");
    }

    internal static byte[] EncodeRequest(Action action)
    {
        string value = action switch
        {
            Action.Status => "status",
            Action.Enable => "enable",
            Action.Disable => "disable",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        return JsonSerializer.SerializeToUtf8Bytes(new { type = "notification-bridge-control", version = Version, action = value });
    }

    internal static Status ReadStatus(MqttBusMessage message, Guid expectedDeviceId)
    {
        if (message is null) throw new ArgumentNullException(nameof(message));
        if (expectedDeviceId == Guid.Empty || !StringComparer.OrdinalIgnoreCase.Equals(message.SourceDeviceId, expectedDeviceId.ToString("D")))
            throw new InvalidDataException("Android control response did not come from the selected #15 device identity.");
        if (message.Payload is null || message.Payload.Length == 0 || message.Payload.Length > MaximumPayloadBytes)
            throw new InvalidDataException("Android control response has an invalid size.");

        using var document = JsonDocument.Parse(message.Payload, new JsonDocumentOptions { MaxDepth = 4 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Android control response is not an object.");
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
            if (!values.TryAdd(property.Name, property.Value)) throw new InvalidDataException("Android control response contains duplicate fields.");

        string[] required = { "type", "version", "forwardingEnabled", "notificationAccessGranted", "listenerBound", "mqttEnabled", "mqttConnected", "notificationSubscriptionReady", "errorCode" };
        if (values.Count != required.Length || required.Any(name => !values.ContainsKey(name)))
            throw new InvalidDataException("Android control response fields do not match the expected version.");
        if (values["type"].ValueKind != JsonValueKind.String || values["type"].GetString() != "notification-bridge-status" ||
            values["version"].ValueKind != JsonValueKind.Number || values["version"].GetInt32() != Version)
            throw new InvalidDataException("Android control response type or version is unsupported.");

        bool ReadBoolean(string name)
        {
            if (values[name].ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("Android control response contains an invalid readiness flag.");
            return values[name].GetBoolean();
        }

        if (values["errorCode"].ValueKind != JsonValueKind.String) throw new InvalidDataException("Android control response error code is invalid.");
        string errorCode = values["errorCode"].GetString() ?? String.Empty;
        if (!ErrorCodePattern.IsMatch(errorCode)) throw new InvalidDataException("Android control response error code is invalid.");

        return new Status(
            ReadBoolean("forwardingEnabled"),
            ReadBoolean("notificationAccessGranted"),
            ReadBoolean("listenerBound"),
            ReadBoolean("mqttEnabled"),
            ReadBoolean("mqttConnected"),
            ReadBoolean("notificationSubscriptionReady"),
            errorCode);
    }
}
