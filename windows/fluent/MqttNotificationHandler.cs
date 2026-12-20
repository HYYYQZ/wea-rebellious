#nullable enable
using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Wea.MqttBus;
using Wea.Notification;

namespace Wea.App;

internal sealed record MqttNotificationResult(NotificationResult Result, NotificationEvent? Event, bool Duplicate = false, string? RejectionStage = null);

/// <summary>Accepts only authenticated, unexpired, explicitly classified device events.</summary>
internal sealed class MqttNotificationHandler
{
    private readonly Guid expectedDevice;
    private readonly NotificationProcessor processor;
    private readonly bool allowNonSynthetic;

    public MqttNotificationHandler(Guid expectedDevice, INotificationSink sink, bool allowNonSynthetic = false)
    {
        if (expectedDevice == Guid.Empty) throw new ArgumentException("A confirmed logical device identity is required.", nameof(expectedDevice));
        this.expectedDevice = expectedDevice;
        this.allowNonSynthetic = allowNonSynthetic;
        processor = new NotificationProcessor(sink ?? throw new ArgumentNullException(nameof(sink)));
    }

    public async Task<MqttNotificationResult> ProcessAsync(MqttBusMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        message.ThrowIfExpired();
        if (!StringComparer.OrdinalIgnoreCase.Equals(message.SourceDeviceId, expectedDevice.ToString("D")))
            throw new UnauthorizedAccessException("Authenticated MQTT notification source did not match the selected device.");
        if (!NotificationParser.TryParse(message.Payload, out var value) || value is null)
            return new MqttNotificationResult(NotificationResult.Rejected, null, RejectionStage: "parse");
        if (!HasAllowedClassification(message.Payload, allowNonSynthetic))
            return new MqttNotificationResult(NotificationResult.Rejected, null, RejectionStage: "classification");
        var result = await processor.ProcessDetailedAsync(expectedDevice, message.Payload, message.ExpiresAtUtc, cancellationToken).ConfigureAwait(false);
        return new MqttNotificationResult(result.Result, value, result.Duplicate);
    }

    private static bool HasAllowedClassification(byte[] payload, bool allowNonSynthetic)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("synthetic", out var marker)) return false;
            if (marker.ValueKind == JsonValueKind.True) return true;
            return allowNonSynthetic && marker.ValueKind == JsonValueKind.False &&
                   document.RootElement.TryGetProperty("sensitive", out var sensitive) &&
                   sensitive.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }
    }
}
