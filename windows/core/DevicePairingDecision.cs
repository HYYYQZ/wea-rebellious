using System;

namespace Wea.Core;

// Facts below must come from a verified pairing/recovery exchange for the
// current selection. ADB selection and disk-record presence are not proof.
internal enum PhonePairingEvidence { Unknown, VerifiedUnpaired, VerifiedSaved, IdentityMismatch }
internal enum PairingNextStep { AwaitVerification, OfferFirstPairing, ResumeExisting, PreserveConfiguration, Ready }

internal static class DevicePairingDecision
{
    internal static PairingNextStep Decide(
        bool selectionStillCurrent,
        PhonePairingEvidence phone,
        Guid registeredDevice,
        Guid verifiedSavedDevice,
        bool existingCredentialsAvailable = false,
        bool authenticatedMqttReady = false)
    {
        if (!selectionStillCurrent) return PairingNextStep.AwaitVerification;
        if (phone == PhonePairingEvidence.IdentityMismatch) return PairingNextStep.PreserveConfiguration;
        if (phone == PhonePairingEvidence.Unknown) return PairingNextStep.AwaitVerification;
        if (phone == PhonePairingEvidence.VerifiedUnpaired)
            return registeredDevice == Guid.Empty && verifiedSavedDevice == Guid.Empty &&
                !existingCredentialsAvailable && !authenticatedMqttReady
                ? PairingNextStep.OfferFirstPairing : PairingNextStep.PreserveConfiguration;
        if (phone == PhonePairingEvidence.VerifiedSaved)
        {
            if (registeredDevice == Guid.Empty || registeredDevice != verifiedSavedDevice || !existingCredentialsAvailable)
                return PairingNextStep.PreserveConfiguration;
            return authenticatedMqttReady ? PairingNextStep.Ready : PairingNextStep.ResumeExisting;
        }
        return PairingNextStep.AwaitVerification;
    }
}
