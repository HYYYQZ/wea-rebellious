using System.Text;

namespace Wea.MqttBus;

public sealed class MqttSyntheticClipboardSender
{
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes("{\"type\":\"synthetic-clipboard-text\",\"version\":1,\"text\":\"WEA synthetic clipboard\"}");
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAANSURBVBhXY2BgYGAAAAAFAAGKM+MAAAAAAElFTkSuQmCC");
    private readonly MqttBusinessBusConnection connection;
    private readonly string deviceId;
    public bool Enabled { get; set; }

    public MqttSyntheticClipboardSender(MqttBusinessBusConnection connection, Guid deviceId)
    {
        this.connection = connection ?? throw new ArgumentNullException(nameof(connection));
        if (deviceId == Guid.Empty) throw new ArgumentException("A selected device is required.", nameof(deviceId));
        this.deviceId = deviceId.ToString("D");
    }

    public Task SendAsync(CancellationToken cancellationToken = default)
    {
        if (!Enabled) throw new InvalidOperationException("Synthetic clipboard sending is disabled.");
        return connection.PublishWithExpiryAsync($"wea/clipboard/{deviceId}/to-device/text", Payload, TimeSpan.FromSeconds(15), cancellationToken: cancellationToken);
    }

    public Task SendPngAsync(CancellationToken cancellationToken = default)
    {
        if (!Enabled) throw new InvalidOperationException("Synthetic clipboard sending is disabled.");
        return connection.PublishWithExpiryAsync($"wea/clipboard/{deviceId}/to-device/png", Png, TimeSpan.FromSeconds(15), cancellationToken: cancellationToken);
    }
}
