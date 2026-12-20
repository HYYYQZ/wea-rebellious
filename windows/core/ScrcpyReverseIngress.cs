#nullable enable
using System;

namespace Wea.Core;

// Offline ingress contract for an existing, explicitly enabled control session.
// The adapter must prove the owned child and paired device out of band. Neither
// an Android clip label nor a field in an incoming packet may grant that proof.
internal readonly record struct ScrcpyReverseActivation(ReverseScope Scope, Guid ControlSession);
internal readonly record struct ScrcpyReverseState(ScrcpyReverseActivation Activation,
    bool UserEnabled, bool OwnsPairedControlSession);
internal readonly record struct ScrcpyReverseObservation(ScrcpyReverseActivation Activation,
    ReverseText Clip, ReverseOrigin Origin, bool Sensitive, bool ChangedAfterEnable);

internal sealed class ScrcpyReverseIngress(ScrcpyReverseActivation activation)
{
    readonly ReverseTextReceipt receipt = new(activation.Scope);

    // Dispatcher-owned; close or revoke before allowing a replacement to start.
    internal void Retire() => receipt.Retire();

    internal bool TryApply(ScrcpyReverseObservation observation, DateTimeOffset now,
        Func<ScrcpyReverseState> current, Func<ReverseText, bool> writeTagged)
    {
        if (activation.ControlSession == Guid.Empty || observation.Activation != activation ||
            !observation.ChangedAfterEnable || observation.Sensitive ||
            observation.Origin is not (ReverseOrigin.VerifiedUserCopy or ReverseOrigin.ObservedNewClipboardChange))
            return false;

        // A bare scrcpy text frame does not prove this is a new, filtered observation.
        // The Windows writer attaches the private origin and exclusion markers atomically.
        return receipt.TryApply(observation.Clip, now, () =>
        {
            var live = current();
            bool same = live.Activation == activation;
            return new ReverseContext(live.Activation.Scope, same && live.UserEnabled,
                same && live.OwnsPairedControlSession, false);
        }, writeTagged);
    }
}
