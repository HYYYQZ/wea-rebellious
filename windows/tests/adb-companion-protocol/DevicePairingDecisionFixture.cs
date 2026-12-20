using System;
using Wea.Core;

internal static class DevicePairingDecisionFixture
{
    internal static void Run(Action<bool, string> check)
    {
        var registered = Guid.Parse("b722d405-5b7b-4dfc-a38c-64d7d58b4e82");
        var different = Guid.Parse("6ea8bb86-cf60-4d23-aa6e-6ada09f7ed96");
        var none = Guid.Empty;
        var u = PhonePairingEvidence.Unknown;
        var n = PhonePairingEvidence.VerifiedUnpaired;
        var p = PhonePairingEvidence.VerifiedSaved;
        var m = PhonePairingEvidence.IdentityMismatch;
        void Expect(string label, PairingNextStep expected, PhonePairingEvidence evidence,
            Guid host, Guid phone, bool credentials = false, bool mqtt = false, bool current = true) =>
            check(DevicePairingDecision.Decide(current, evidence, host, phone, credentials, mqtt) == expected, label);

        Expect("ADB selection without verified phone facts stays pending", PairingNextStep.AwaitVerification, u, none, none);
        Expect("registered profile alone is not verified recovery", PairingNextStep.AwaitVerification, u, registered, registered, true);
        Expect("MQTT status without a selection-bound proof is not ready", PairingNextStep.AwaitVerification, u, registered, registered, true, true);
        Expect("verified new phone without prior state can be offered pairing", PairingNextStep.OfferFirstPairing, n, none, none);
        Expect("cleared phone with an existing PC profile cannot fall back to pairing", PairingNextStep.PreserveConfiguration, n, registered, none, true);
        Expect("contradictory evidence cannot offer initial pairing", PairingNextStep.PreserveConfiguration, n, none, different);
        Expect("credentials without a PC profile prevent initial pairing", PairingNextStep.PreserveConfiguration, n, none, none, true);
        Expect("lost receipt or missing PC registration never triggers pairing", PairingNextStep.PreserveConfiguration, p, none, registered);
        Expect("missing PC credentials are not generated during recovery", PairingNextStep.PreserveConfiguration, p, registered, registered);
        Expect("different saved identity is not routed to recovery", PairingNextStep.PreserveConfiguration, p, registered, different, true, true);
        Expect("identity mismatch never triggers delivery", PairingNextStep.PreserveConfiguration, m, none, none);
        Expect("matching persisted identity may resume but is not MQTT ready", PairingNextStep.ResumeExisting, p, registered, registered, true);
        Expect("matching identity plus fresh authenticated MQTT status is ready", PairingNextStep.Ready, p, registered, registered, true, true);
        Expect("stale verified new selection cannot pair", PairingNextStep.AwaitVerification, n, none, none, current: false);
        Expect("stale authenticated result cannot report ready", PairingNextStep.AwaitVerification, p, registered, registered, true, true, false);
    }
}
