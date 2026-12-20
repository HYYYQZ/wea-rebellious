using System;
using System.Windows;
using Wea.Core;

namespace Wea.App;

// Prepared only; no system clipboard access until a live receipt adapter calls Apply.
internal static class ReverseClipboardWindowsWrite
{
    internal const string OriginFormat = "WEA.ReverseClipboard.MessageId.v1";
    internal const string ExclusionFormat = "ExcludeClipboardContentFromMonitorProcessing";

    internal static DataObject Build(ReverseText message) => Build(message.MessageId, message.Text);

    private static DataObject Build(Guid messageId, string text)
    {
        if (messageId == Guid.Empty || !ReverseClipboardPolicy.ValidText(text))
            throw new ArgumentException("Invalid reverse clipboard message.", nameof(text));

        var data = new DataObject();
        data.SetData(DataFormats.UnicodeText, text, false);
        data.SetData(OriginFormat, messageId.ToString("N"), false);
        data.SetData(ExclusionFormat, Array.Empty<byte>(), false);
        return data;
    }

    internal static bool Apply(Guid messageId, string text)
    {
        // Text and both marks belong to one clipboard update. Do not use SetText +
        // a second mark write, or retry after an ambiguous OS result.
        try { Clipboard.SetDataObject(Build(messageId, text), true); }
        catch (System.Runtime.InteropServices.ExternalException) { return false; }
        return true;
    }
}