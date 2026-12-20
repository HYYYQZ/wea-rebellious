using System;
using System.Text.Json;
using Wea.Core;

static class InitialMqttDeliveryFixture {
 internal static void Run(Action<bool,string> check) {
  var selected = new object();
  var another = new object();
  var registry = new DeviceIdentityRegistry();
  var pending = registry.CreateDevice();
  var other = registry.CreateDevice();
  registry.BindConfirmed("22", other);

  // Offline fixture only; the saved result is simulated, not a readiness signal.
  var gate = NewAttempt();
  string serialized = null;
  PairingDeliveryGate NewAttempt() => new PairingDeliveryGate(selected, "11", TimeProvider.System, TimeSpan.FromSeconds(20));
  bool Offer(object channel, string transport) {
   if (!gate.TryConsume(channel, transport)) return false;
   serialized = MqttPairingPayload.Serialize(21883, pending, "fixture", "synthetic-only");
   return true;
  }
  void RegisterReceipt(bool confirmedSaved) {
   if (confirmedSaved) registry.BindConfirmed("11", pending);
  }

  check(!Offer(selected, "11") && serialized == null, "no configuration serialized before phone approval");
  check(gate.ApproveFromPhone(selected, true) && !Offer(another, "11") && serialized == null,
    "replacement channel cannot obtain the four configuration fields");
  check(!registry.TryResolve("11", out _), "no transport binding for a rejected transfer");
  gate = NewAttempt();
  check(gate.ApproveFromPhone(selected, true) && !Offer(selected, "22") && serialized == null,
    "changed device selection cannot obtain the configuration");
  check(registry.TryResolve("22", out var stillBound) && stillBound == other, "other device binding unchanged");
  gate = NewAttempt();
  check(gate.ApproveFromPhone(selected, true), "fixture phone approval before disconnection");
  gate.Cancel();
  check(!Offer(selected, "11") && serialized == null, "cancelled attempt cannot serialize configuration");

  gate = NewAttempt();
  check(gate.ApproveFromPhone(selected, true) && Offer(selected, "11"), "same live selection can serialize");
  using var payload = JsonDocument.Parse(serialized);
  var root = payload.RootElement;
  check(root.GetProperty("version").GetInt32() == 1 && root.GetProperty("brokerHost").GetString() == "127.0.0.1" &&
    root.GetProperty("deviceId").GetString() == pending.ToString("D") && root.GetProperty("brokerPort").GetInt32() == 21883 &&
    root.GetProperty("username").GetString() == "fixture" && root.GetProperty("password").GetString() == "synthetic-only",
    "existing export serializer carries the expected fixture fields");
  RegisterReceipt(false);
  check(!registry.TryResolve("11", out _), "serialization or negative receipt does not register transport");
  RegisterReceipt(true);
  check(registry.TryResolve("11", out var bound) && bound == pending, "saved receipt allows a logical transport binding");
  check(!Offer(selected, "11"), "confirmation cannot be replayed after successful delivery");
 }
}