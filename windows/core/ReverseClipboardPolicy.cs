#nullable enable
using System;
using System.Collections.Generic;
using System.Text;

namespace Wea.Core;

// Offline contract only. An adapter must bind this proof to the live authenticated
// peer and supply origin evidence from the actual platform, not from payload claims.
internal readonly record struct ReverseScope(Guid Device, Guid Epoch);
internal readonly record struct ReverseContext(ReverseScope Scope, bool OptedIn, bool Authenticated, bool ForegroundCanRead);
internal enum ReverseOrigin { Unknown, VerifiedUserCopy, RemoteWrite, LocalInput, ObservedNewClipboardChange }
internal enum ReverseDecision { Denied, ExplicitOnly, SuppressEcho, Accepted }
internal readonly record struct ReverseText(ReverseScope Scope, Guid MessageId, ulong Sequence,
    DateTimeOffset ExpiresAt, string Text);

internal static class ReverseClipboardPolicy
{
    internal const int MaxTextBytes = 64 * 1024;
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(15);
    static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static bool ValidScope(ReverseContext c) =>
        c.OptedIn && c.Authenticated && c.Scope.Device != Guid.Empty && c.Scope.Epoch != Guid.Empty;

    internal static ReverseDecision MayRead(ReverseContext c, ReverseOrigin origin, bool explicitAction)
    {
        if (!ValidScope(c) || !c.ForegroundCanRead) return ReverseDecision.Denied;
        if (origin is ReverseOrigin.RemoteWrite or ReverseOrigin.LocalInput) return ReverseDecision.SuppressEcho;
        return explicitAction || origin == ReverseOrigin.VerifiedUserCopy ?
            ReverseDecision.Accepted : ReverseDecision.ExplicitOnly;
    }

    internal static bool ValidText(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > MaxTextBytes || text.Contains('\0')) return false;
        try { return StrictUtf8.GetByteCount(text) <= MaxTextBytes; }
        catch (EncoderFallbackException) { return false; }
    }
}

// One gate per authenticated activation (including consent off/on). Never reuse
// an epoch after replacement/disconnect. Must be called serially by the clipboard
// owner; the writer atomically applies content plus its private origin marker.
internal sealed class ReverseTextReceipt(ReverseScope scope)
{
    readonly HashSet<Guid> seen = new();
    ulong latest;
    bool retired;
    internal void Retire() => retired = true;

    internal bool TryApply(ReverseText clip, DateTimeOffset now, Func<ReverseContext> current,
        Func<ReverseText, bool> writeWithOriginMarker)
    {
        var c = current();
        if (retired || !ReverseClipboardPolicy.ValidScope(c) || c.Scope != scope || clip.Scope != scope ||
            clip.MessageId == Guid.Empty || clip.Sequence <= latest || seen.Count >= 4096 ||
            clip.ExpiresAt <= now || clip.ExpiresAt - now > ReverseClipboardPolicy.Lifetime ||
            !ReverseClipboardPolicy.ValidText(clip.Text) || !seen.Add(clip.MessageId)) return false;

        latest = clip.Sequence; // Consume even failed writes; never replay after reconnect.
        c = current();
        return !retired && ReverseClipboardPolicy.ValidScope(c) && c.Scope == scope && writeWithOriginMarker(clip);
    }
}
