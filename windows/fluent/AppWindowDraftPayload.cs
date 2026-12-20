#if WEA_LOCAL_DRAFT_PREVIEW
using System;
using System.Text;

namespace Wea.Fluent;

// The preview does not inject system shortcuts or read the Windows clipboard.
// Preserve the entire Unicode paragraph; reject rather than truncate or split.
internal static class AppWindowDraftPayload
{
    internal const int MaximumBytes = 64 * 1024;
    static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static byte[] Encode(string draft)
    {
        if (string.IsNullOrEmpty(draft) || draft.Length > MaximumBytes || draft.Contains('\u0000'))
            return null;
        try
        {
            return StrictUtf8.GetByteCount(draft) <= MaximumBytes ? StrictUtf8.GetBytes(draft) : null;
        }
        catch (EncoderFallbackException) { return null; }
    }
}
#endif