using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Wea.Core;

namespace Wea.App;

// An authentication attempt can reach the existing WEA MQTT port without
// registering the candidate as a confirmed device in PortMappingManager.
internal sealed class UsbResumeReverse : IDisposable
{
    private readonly Func<IList<AdbPortMappingEntry>> read;
    private readonly Action remove;
    private readonly string serial;
    private readonly string local;
    private readonly string remote;
    private bool created;

    private UsbResumeReverse(string serial, int desktopPort, int androidPort, Func<IList<AdbPortMappingEntry>> read, Action remove)
    {
        this.serial = serial;
        this.read = read;
        this.remove = remove;
        local = "tcp:" + androidPort.ToString(CultureInfo.InvariantCulture);
        remote = "tcp:" + desktopPort.ToString(CultureInfo.InvariantCulture);
    }

    internal static UsbResumeReverse Open(PortMappingRule preset, int brokerPort, AdbDevice candidate)
    {
        if (preset == null || !preset.IsMqttPreset || preset.Direction != PortMappingDirection.Reverse ||
            !MqttPortDefaults.IsPresetAndroidPort(preset.AndroidPort) || !preset.DesiredEnabled || preset.WindowsPort != brokerPort ||
            candidate == null || candidate.State != "device" || String.IsNullOrEmpty(candidate.Transport) ||
            String.IsNullOrEmpty(candidate.TransportId))
            throw new InvalidOperationException("Recovery requires an enabled MQTT preset and a current USB candidate.");

        var serial = candidate.Transport;
        var epoch = candidate.TransportId;
        return OpenCore(serial, brokerPort,
            () => AdbHostDiscovery.WithTestReverse(s => AdbHostDiscovery.QueryTestReverse(s, serial, epoch), 1200),
            () => AdbHostDiscovery.WithTestReverse(s => { AdbHostDiscovery.CreateTestReverse(s, epoch, brokerPort, preset.AndroidPort); return true; }, 1200),
            () => AdbHostDiscovery.WithTestReverse(s => { AdbHostDiscovery.RemovePinnedReverse(s, epoch, preset.AndroidPort); return true; }, 1200),preset.AndroidPort);
    }

    internal static UsbResumeReverse OpenCore(string serial, int brokerPort,
        Func<IList<AdbPortMappingEntry>> read, Action create, Action remove, int androidPort=MqttPortDefaults.AndroidPort)
    {
        var result = new UsbResumeReverse(serial, brokerPort, androidPort, read, remove);
        var entries = result.ReadLocal();
        if (result.IsExact(entries)) return result; // Borrow; never claim or delete this entry.
        if (entries.Count != 0) throw new InvalidOperationException("The Android MQTT port is occupied by another mapping.");
        create(); // norebind; if acknowledgement is lost, do not assume ownership.
        result.created = true;
        try
        {
            if (!result.IsExact(result.ReadLocal())) throw new InvalidOperationException("Cannot verify the USB recovery mapping.");
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private List<AdbPortMappingEntry> ReadLocal()
    {
        var entries = read();
        if (entries == null || entries.Any(e => e == null)) throw new InvalidDataException("Cannot verify the reverse mapping list.");
        return entries.Where(e => e.LocalEndpoint == local).ToList();
    }

    private bool IsExact(IList<AdbPortMappingEntry> entries) => entries.Count == 1 &&
        entries[0].Transport == serial && entries[0].RemoteEndpoint == remote;

    public void Dispose()
    {
        if (!created) return;
        created = false;
        try
        {
            if (IsExact(ReadLocal())) remove();
        }
        catch (Exception error) when (error is IOException || error is TimeoutException ||
            error is InvalidOperationException || error is System.Net.Sockets.SocketException)
        {
            // Unknown state: leave the mapping untouched. Never try name-based
            // deletion or clear all mappings after a USB connection changes.
        }
    }
}
