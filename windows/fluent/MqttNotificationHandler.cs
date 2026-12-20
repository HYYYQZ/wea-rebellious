#nullable enable
using System;
using System.Text.Json;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Wea.MqttBus;
using Wea.Notification;

namespace Wea.App;

internal sealed record MqttNotificationResult(NotificationResult Result, NotificationEvent? Event, bool Duplicate = false, string? RejectionStage = null, bool Filtered = false);

/// <summary>Accepts only authenticated, unexpired, explicitly classified device events.</summary>
internal sealed class MqttNotificationHandler
{
    private readonly Guid expectedDevice;
    private readonly NotificationProcessor processor;
    private readonly bool allowNonSynthetic;
    private readonly NotificationChannelFilter? channelFilter;
    private readonly object blockedSync = new();
    private readonly HashSet<Guid> blockedIds = new();
    private readonly Queue<Guid> blockedOrder = new();

    public MqttNotificationHandler(Guid expectedDevice, INotificationSink sink, bool allowNonSynthetic = false, NotificationChannelFilter? channelFilter = null)
    {
        if (expectedDevice == Guid.Empty) throw new ArgumentException("A confirmed logical device identity is required.", nameof(expectedDevice));
        this.expectedDevice = expectedDevice;
        this.allowNonSynthetic = allowNonSynthetic;
        this.channelFilter = channelFilter;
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
        if (!HasAllowedClassification(message.Payload, allowNonSynthetic, out var synthetic))
            return new MqttNotificationResult(NotificationResult.Rejected, null, RejectionStage: "classification");
        cancellationToken.ThrowIfCancellationRequested();
        if (!synthetic && channelFilter is not null)
        {
            lock (blockedSync)
            {
                if (blockedIds.Contains(value.EventId))
                    return new MqttNotificationResult(NotificationResult.Accepted, value, Duplicate: true, Filtered: true);
                if (channelFilter.IsBlocked(expectedDevice, value))
                {
                    blockedIds.Add(value.EventId);
                    blockedOrder.Enqueue(value.EventId);
                    while (blockedOrder.Count > 512) blockedIds.Remove(blockedOrder.Dequeue());
                    return new MqttNotificationResult(NotificationResult.Accepted, value, Filtered: true);
                }
            }
        }
        var result = await processor.ProcessDetailedAsync(expectedDevice, message.Payload, message.ExpiresAtUtc, cancellationToken).ConfigureAwait(false);
        if (!synthetic && result.Result == NotificationResult.Accepted && !result.Duplicate)
            channelFilter?.Remember(expectedDevice, value, DateTimeOffset.UtcNow);
        return new MqttNotificationResult(result.Result, value, result.Duplicate);
    }

    private static bool HasAllowedClassification(byte[] payload, bool allowNonSynthetic, out bool synthetic)
    {
        synthetic = false;
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("synthetic", out var marker)) return false;
            if (marker.ValueKind == JsonValueKind.True) { synthetic = true; return true; }
            return allowNonSynthetic && marker.ValueKind == JsonValueKind.False &&
                   document.RootElement.TryGetProperty("sensitive", out var sensitive) &&
                   sensitive.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }
    }
}
