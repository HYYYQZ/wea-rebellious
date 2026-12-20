using System;
using System.Collections.Generic;
using Wea.Core;

namespace Wea.App;

internal static class PairedDeviceLookup
{
    // confirmedTransport must come from the manager's exact current identity
    // check. usbCandidate must have matched an exact-device hint and fresh USB
    // evidence. Then deny ambiguous inventory even if one candidate looked good.
    internal static AdbDevice Resolve(IList<AdbDevice> inventory, string confirmedTransport, AdbDevice usbCandidate)
    {
        if (inventory == null) return null;
        string transport = confirmedTransport ?? usbCandidate?.Transport;
        if (String.IsNullOrWhiteSpace(transport)) return null;
        AdbDevice match = null;
        foreach (var row in inventory)
        {
            if (row?.Transport != transport) continue;
            if (match != null || row.State != "device" || String.IsNullOrWhiteSpace(row.TransportId)) return null;
            match = row;
        }
        if (match == null || (confirmedTransport == null && usbCandidate.TransportId != match.TransportId)) return null;
        foreach (var row in inventory)
            if (row != null && row.Transport != match.Transport && row.TransportId == match.TransportId) return null;
        return match;
    }
}
