#if WEA_Z2R_TEST
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wea.Core;

namespace Wea.App;

// Explicit #2 instrumentation test helper only. The product app inventory does
// not call this class as an automatic fallback when MQTT metadata is offline.
// It does not read Android notifications or install anything.
internal static class TestCompanionInventory
{
    private static readonly Regex Package = new("^[A-Za-z_][A-Za-z0-9_]*(?:\\.[A-Za-z_][A-Za-z0-9_]*)+$", RegexOptions.CultureInvariant);

    internal static IDictionary<string, AppMetadata> Read(string transport) =>
        Parse(AdbHostDiscovery.QueryTestCompanionMetadata(transport, 30000));

    internal static IDictionary<string, AppMetadata> Parse(string output)
    {
        if (output is null || output.Length > 2_097_152) throw new InvalidDataException("Invalid metadata response size");
        var apps = new Dictionary<string, AppMetadata>(StringComparer.Ordinal);
        int? count = null, code = null;
        foreach (string raw in output.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            const string recordPrefix = "INSTRUMENTATION_STATUS: wea_record=";
            const string resultPrefix = "INSTRUMENTATION_RESULT: wea_result=";
            const string exitPrefix = "INSTRUMENTATION_CODE: ";
            if (line.StartsWith(recordPrefix, StringComparison.Ordinal))
            {
                if (count.HasValue || apps.Count >= 2000) throw new InvalidDataException("Invalid metadata response order");
                string encoded = line[recordPrefix.Length..];
                if (encoded.Length > 30000) throw new InvalidDataException("Metadata item too large");
                byte[] bytes;
                try { bytes = Convert.FromBase64String(encoded); }
                catch (FormatException) { throw new InvalidDataException("Invalid metadata record encoding"); }
                using var doc = JsonDocument.Parse(bytes);
                var item = doc.RootElement;
                string package = item.GetProperty("package").GetString();
                string label = item.GetProperty("label").GetString();
                if (package is null || package.Length > 255 || !Package.IsMatch(package) || package == "org.wea.companion" || label is null || label.Length > 256)
                    throw new InvalidDataException("Invalid metadata record");
                byte[] icon = null;
                var iconValue = item.GetProperty("icon");
                if (iconValue.ValueKind != JsonValueKind.Null)
                {
                    string iconText = iconValue.GetString();
                    if (iconText is null || iconText.Length > 22000) throw new InvalidDataException("Invalid icon");
                    try { icon = Convert.FromBase64String(iconText); }
                    catch (FormatException) { throw new InvalidDataException("Invalid icon encoding"); }
                    if (icon.Length > 16384) throw new InvalidDataException("Icon too large");
                }
                var value = new AppMetadata { Label = label, IconPng = icon, IsSystem = item.GetProperty("system").GetBoolean(), HasLauncher = true };
                if (!apps.TryAdd(package, value)) throw new InvalidDataException("Duplicate package");
            }
            else if (line.StartsWith(resultPrefix, StringComparison.Ordinal))
            {
                string value = line[resultPrefix.Length..];
                if (count.HasValue || !value.StartsWith("complete:", StringComparison.Ordinal) ||
                    !int.TryParse(value[9..], out int parsed) || parsed < 0 || parsed > 2000)
                    throw new InvalidDataException("Metadata query failed");
                count = parsed;
            }
            else if (line.StartsWith(exitPrefix, StringComparison.Ordinal))
            {
                if (code.HasValue || !int.TryParse(line[exitPrefix.Length..], out int parsed)) throw new InvalidDataException("Invalid instrumentation exit");
                code = parsed;
            }
        }
        if (!count.HasValue || count.Value != apps.Count || code != -1) throw new InvalidDataException("Incomplete or failed metadata query");
        return apps;
    }
}
#endif
