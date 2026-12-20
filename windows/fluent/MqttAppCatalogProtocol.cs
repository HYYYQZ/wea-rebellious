using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Wea.MqttBus;

namespace Wea.App;

internal static class MqttAppCatalogProtocol
{
    private const int MaximumPayloadBytes = 1024 * 1024;
    private const int MaximumEntries = 2000;
    private const int MaximumIconBytes = 262144;

    public static byte[] EncodeRequest(IReadOnlyCollection<string> packages)
    {
        var request = new Dictionary<string, object> { ["type"] = "app-catalog-request", ["version"] = 1 };
        if (packages is not null)
        {
            if (packages.Count > MaximumEntries || packages.Any(package => !IsValidPackage(package)))
                throw new ArgumentException("Invalid or oversized Android app catalog request.", nameof(packages));
            request["packages"] = packages.Distinct(StringComparer.Ordinal).ToArray();
        }
        return JsonSerializer.SerializeToUtf8Bytes(request);
    }

    public static AppCatalog ReadResponse(MqttBusMessage message, IReadOnlyCollection<string> expectedPackages)
    {
        ArgumentNullException.ThrowIfNull(message);
        message.ThrowIfExpired();
        var expected = expectedPackages is null ? null : new HashSet<string>(expectedPackages, StringComparer.Ordinal);
        if (message.Payload is null || message.Payload.Length is 0 or > MaximumPayloadBytes)
            throw new AppMetadataProtocolException("Android app catalog response is outside the size limit.");

        using var document = JsonDocument.Parse(message.Payload, new JsonDocumentOptions { MaxDepth = 8, CommentHandling = JsonCommentHandling.Disallow });
        var root = document.RootElement;
        bool responseType = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("type", out var typeValue) &&
                            typeValue.ValueKind == JsonValueKind.String && typeValue.GetString() == "app-catalog-response";
        bool validVersion = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("version", out var versionValue) &&
                            versionValue.TryGetInt32(out int protocolVersion) && protocolVersion == 1;
        if (!responseType || !validVersion)
        {
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("type", out var errorType) && errorType.ValueKind == JsonValueKind.String && errorType.GetString() == "app-catalog-error")
            {
                string code = root.TryGetProperty("code", out var codeValue) && codeValue.ValueKind == JsonValueKind.String ? codeValue.GetString() : "unknown";
                if (code.Length > 64 || code.Any(char.IsControl)) code = "invalid";
                throw new AppMetadataProtocolException("Android app catalog service returned error: " + code + ".");
            }
            throw new AppMetadataProtocolException("Android app catalog response type or version is invalid.");
        }
        if (!root.TryGetProperty("apps", out var apps) || apps.ValueKind != JsonValueKind.Array || apps.GetArrayLength() > MaximumEntries)
            throw new AppMetadataProtocolException("Android app catalog response count is invalid.");

        var metadata = new Dictionary<string, AppMetadata>(StringComparer.Ordinal);
        foreach (var item in apps.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("package", out var packageValue) || packageValue.ValueKind != JsonValueKind.String)
                throw new AppMetadataProtocolException("Android app catalog entry has no package identity.");
            string package = packageValue.GetString();
            if (!IsValidPackage(package) || metadata.ContainsKey(package) || expected is not null && !expected.Contains(package))
                throw new AppMetadataProtocolException("Android app catalog contains an invalid or duplicate package identity.");
            if (!item.TryGetProperty("hasLauncher", out var launcher) || launcher.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
                throw new AppMetadataProtocolException("Android app catalog launcher classification is invalid.");
            if (!item.TryGetProperty("system", out var system) || system.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new AppMetadataProtocolException("Android app catalog classification is invalid.");

            string label = item.TryGetProperty("label", out var labelValue) && labelValue.ValueKind == JsonValueKind.String
                ? labelValue.GetString() : package;
            byte[] icon = null;
            if (item.TryGetProperty("iconPngBase64", out var iconValue) && iconValue.ValueKind != JsonValueKind.Null)
            {
                if (iconValue.ValueKind != JsonValueKind.String || iconValue.GetString().Length > (MaximumIconBytes * 4 / 3) + 8)
                    throw new AppMetadataProtocolException("Android app catalog icon is outside the size limit.");
                try { icon = Convert.FromBase64String(iconValue.GetString()); }
                catch (FormatException error) { throw new AppMetadataProtocolException("Android app catalog icon encoding is invalid.", error); }
                if (icon.Length > MaximumIconBytes) throw new AppMetadataProtocolException("Android app catalog icon is outside the size limit.");
            }
            bool? hasLauncher = launcher.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            };
            metadata.Add(package, new AppMetadata { Label = label, IconPng = icon, IsSystem = system.GetBoolean(), HasLauncher = hasLauncher });
        }

        return new AppCatalog(metadata.Keys.ToArray(), metadata);
    }

    public static AppCatalog ReadLaunchableCandidatesResponse(MqttBusMessage message)
    {
        var catalog = ReadResponse(message, expectedPackages: null);
        if (catalog.Metadata.Values.Any(value => value?.HasLauncher != true))
            throw new AppMetadataProtocolException("Android candidate catalog contains an entry that is not confirmed launchable.");
        return catalog;
    }

    private static bool IsValidPackage(string package)
    {
        if (string.IsNullOrWhiteSpace(package) || package.Length > 255) return false;
        bool segmentStart = true;
        foreach (char value in package)
        {
            if (value == '.')
            {
                if (segmentStart) return false;
                segmentStart = true;
                continue;
            }
            if (!(char.IsAsciiLetterOrDigit(value) || value == '_')) return false;
            segmentStart = false;
        }
        return !segmentStart;
    }
}
