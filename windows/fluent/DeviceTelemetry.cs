using System;
using System.Collections.Generic;
using System.Globalization;
using Wea.Core;

namespace Wea.App;

internal enum RadioReading { Unknown, NotConnected, AccessDenied, CommandFailed, Unrecognized, Ambiguous }

internal sealed record DeviceTelemetrySnapshot(int? BatteryPercent, bool? Charging, int? CellularLevel, int? WifiDbm,
    RadioReading CellularState = RadioReading.Unknown, RadioReading WifiState = RadioReading.Unknown, int? CellularGeneration = null);

internal static class DeviceTelemetry
{
    internal static DeviceTelemetrySnapshot Read(string epoch) => Parse(AdbHostDiscovery.ReadDeviceTelemetryFields(epoch));

    // Keep unknown or failed probes visible; hide only a positive disconnected result.
    internal static bool ShowWifi(DeviceTelemetrySnapshot sample) =>
        sample?.WifiState != RadioReading.NotConnected;

    internal static string CellularBadge(DeviceTelemetrySnapshot sample) => sample?.CellularLevel is >= 1 and <= 4
        ? sample.CellularGeneration switch { 4 => "4G", 5 => "5G", _ => "" } : "";

    internal static int? WifiLevel(int? rssi) => rssi switch
    {
        >= -55 and <= -1 => 4,
        >= -65 and < -55 => 3,
        >= -75 and < -65 => 2,
        >= -126 and < -75 => 1,
        _ => null
    };

    internal static (string Radio, string Battery, string Detail) FormatCompact(DeviceTelemetrySnapshot sample)
    {
        var cell = sample?.CellularLevel;
        var wifi = sample?.WifiDbm;
        var percent = sample?.BatteryPercent;
        bool charging = sample?.Charging == true;
        int? wifiLevel = WifiLevel(wifi);
        string radio = $"M{cell?.ToString() ?? "\u2014"}" +
            (ShowWifi(sample) ? $" W{wifiLevel?.ToString() ?? "\u2014"}" : "");
        string battery = (percent.HasValue ? $"{percent}%" : "\u2014") + (charging ? "\u26A1" : "");
        string badge = CellularBadge(sample);
        string detail = "\u79FB\u52A8\u4FE1\u53F7\uFF1A" + (cell.HasValue ? $"{cell}/4" + (badge.Length > 0 ? $" ({badge})" : "") : DescribeUnknown(sample?.CellularState)) +
            (ShowWifi(sample) ? "\uFF1BWi-Fi\uFF1A" + (wifi.HasValue ? $"{wifi} dBm" : DescribeUnknown(sample?.WifiState)) : "") +
            "\uFF1B\u7535\u91CF\uFF1A" + (percent.HasValue ? $"{percent}%" : "\u672A\u77E5");
        if (charging) detail += "\uFF0C\u6B63\u5728\u5145\u7535";
        return (radio, battery, detail);
    }

    internal static string DescribeUnknown(RadioReading? state) => state switch
    {
        RadioReading.NotConnected => "\u672A\u8FDE\u63A5",
        RadioReading.AccessDenied => "\u7CFB\u7EDF\u672A\u5141\u8BB8\u8BFB\u53D6",
        RadioReading.CommandFailed => "\u72B6\u6001\u8BFB\u53D6\u5931\u8D25",
        RadioReading.Unrecognized => "\u7CFB\u7EDF\u672A\u8FD4\u56DE\u53EF\u7528\u8BFB\u6570",
        RadioReading.Ambiguous => "\u5B58\u5728\u591A\u4E2A\u4E0D\u540C\u7684\u8BFB\u6570",
        _ => "\u672A\u77E5",
    };

    // The registry exposes the default phone directly. Only treat it as the data
    // phone when active data and default subscription agree; otherwise retain
    // the consensus fallback instead of inferring a slot from subscription IDs.
    static string[] SelectCellularRows(string[] lines)
    {
        int? Unique(string key)
        {
            int? result = null;
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (!line.StartsWith(key, StringComparison.Ordinal)) continue;
                if (!int.TryParse(line.AsSpan(key.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int id)
                    || (result.HasValue && id != result)) return null;
                result = id;
            }
            return result;
        }
        int? active = Unique("cellActiveSub="), phone = Unique("cellDefaultPhone=");
        if (!active.HasValue || active != Unique("cellDefaultSub=") || !phone.HasValue) return lines;
        var selected = new List<string>();
        int? current = null;
        bool foundPhone = false;
        foreach (var raw in lines)
        {
            string line = raw.Trim();
            if (line.StartsWith("cellPhone=", StringComparison.Ordinal))
            {
                current = int.TryParse(line.AsSpan("cellPhone=".Length), NumberStyles.None,
                    CultureInfo.InvariantCulture, out int id) ? id : null;
                foundPhone |= current == phone;
            }
            else if (current == phone || !(line.StartsWith("cell=", StringComparison.Ordinal)
                || line.StartsWith("cellRat=", StringComparison.Ordinal))) selected.Add(raw);
        }
        return foundPhone ? selected.ToArray() : lines;
    }

    internal static DeviceTelemetrySnapshot Parse(string output)
    {
        var fields = new Dictionary<string, int>(StringComparer.Ordinal);
        var conflicts = new HashSet<string>(StringComparer.Ordinal);
        if (output != null && output.Length <= 2048)
        {
            foreach (var line in SelectCellularRows(output.Split('\n')))
            {
                string[] parts = line.Trim().Split('=');
                if (parts.Length != 2 || parts[0] is not ("level" or "scale" or "status" or "cell" or "cellRat" or "wifi" or "cellProbe" or "wifiProbe") ||
                    !int.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value))
                    continue;
                // Invalid/sentinel modem and Wi-Fi rows must not mask a separate valid reading.
                if ((parts[0] == "cell" && (value < 1 || value > 4)) ||
                    (parts[0] == "cellRat" && (value % 10 is < 1 or > 4 || value / 10 is not (0 or 4 or 5))) ||
                    (parts[0] == "wifi" && (value < -126 || value > -1))) continue;
                if (fields.TryGetValue(parts[0], out int previous) && previous != value) conflicts.Add(parts[0]);
                fields[parts[0]] = value;
            }
        }
        int? Field(string name, int minimum, int maximum) =>
            !conflicts.Contains(name) && fields.TryGetValue(name, out int value) && value >= minimum && value <= maximum
                ? value : null;
        int? level = Field("level", 0, 100000), scale = Field("scale", 1, 100000);
        int? percent = level.HasValue && scale.HasValue && level <= scale
            ? (int)Math.Round(100.0 * level.Value / scale.Value, MidpointRounding.AwayFromZero) : null;
        // Android BATTERY_STATUS: 1=unknown, 2=charging, 3=discharging, 4=not charging, 5=full.
        bool? charging = Field("status", 1, 5) switch { 2 => true, 3 or 4 or 5 => false, _ => null };
        // Android cellular level 0 means none or unknown; -127 is a common invalid Wi-Fi RSSI.
        RadioReading RadioState(string field, int? reading) => reading.HasValue ? RadioReading.Unknown
            : conflicts.Contains(field) ? RadioReading.Ambiguous
            : Field(field + "Probe", 0, 3) switch
            {
                0 => RadioReading.CommandFailed,
                1 => RadioReading.Unrecognized,
                2 => RadioReading.NotConnected,
                3 => RadioReading.AccessDenied,
                _ => RadioReading.Unknown,
            };
        int? cell = Field("cell", 1, 4), wifi = Field("wifi", -126, -1);
        int? pairedRat = Field("cellRat", 41, 54);
        int? generation = cell.HasValue && pairedRat.HasValue && pairedRat.Value % 10 == cell.Value
            ? pairedRat.Value / 10 : null;
        return new(percent, charging, cell, wifi, RadioState("cell", cell), RadioState("wifi", wifi), generation);
    }
}
