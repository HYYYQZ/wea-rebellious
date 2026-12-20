using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Wea.Core {
 // Isolated probe only. No real configuration, registration or Ready status.
 internal static class PairingConfigProbe {
  internal static readonly Guid FixtureId = Guid.Parse("9ee66527-207d-4e16-95d1-31a53207f52d");
  internal enum Result { Aborted, Rejected, TestSaved }

  internal enum StageDecision { NotStaged, AlreadyConfigured, Staged, AlreadyForeground }

  // Only a structured ContentProvider reply may affect UI status. It is not a
  // verified pairing identity, registration, or health signal.
  internal static StageDecision ParseStageReply(string result) {
   if (string.IsNullOrEmpty(result) || result.Length > 512) return StageDecision.NotStaged;
   var match = Regex.Match(result.Trim(), @"\AResult:\s*Bundle\[\{(?<fields>[^{}\[\]\r\n]+)\}\]\z");
   if (!match.Success) return StageDecision.NotStaged;
   var fields = new System.Collections.Generic.Dictionary<string, bool>(StringComparer.Ordinal);
   foreach (var part in match.Groups["fields"].Value.Split(',')) {
    var kv = part.Trim().Split('=');
    if (kv.Length != 2 || kv[0] is not ("staged" or "foreground" or "alreadyConfigured") ||
        kv[1] is not ("true" or "false") || !fields.TryAdd(kv[0], kv[1] == "true"))
     return StageDecision.NotStaged;
   }
   if (!fields.TryGetValue("staged", out var staged)) return StageDecision.NotStaged;
   bool foreground = fields.TryGetValue("foreground", out var shown) && shown;
   if (fields.TryGetValue("alreadyConfigured", out var exists) && exists)
    return !staged && !foreground ? StageDecision.AlreadyConfigured : StageDecision.NotStaged;
   if (!staged || !fields.ContainsKey("foreground")) return StageDecision.NotStaged;
   return foreground ? StageDecision.AlreadyForeground : StageDecision.Staged;
  }

  internal static async Task<Result> ExchangeAsync(SslStream channel, string transportId,
      Func<bool> isCurrent, CancellationToken cancellation) {
   if (!channel.IsAuthenticated || !channel.IsMutuallyAuthenticated || !channel.IsEncrypted)
    throw new InvalidOperationException("Authenticated pairing channel required");
   using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
   deadline.CancelAfter(TimeSpan.FromSeconds(20));
   var ct = deadline.Token;
   var gate = new PairingDeliveryGate(channel, transportId, TimeProvider.System, TimeSpan.FromSeconds(20));
   try {
    if (!isCurrent()) return Result.Aborted;
    await channel.WriteAsync(new byte[] { 0x53 }.AsMemory(), ct);
    byte[] reply = new byte[1];
    if (await channel.ReadAsync(reply.AsMemory(), ct) == 0) return Result.Aborted;
    if (reply[0] != 0x41 || !isCurrent() ||
        !gate.ApproveFromPhone(channel, true) || !gate.TryConsume(channel, transportId))
     return Result.Aborted;

    byte[] payload = Encoding.UTF8.GetBytes(MqttPairingPayload.Serialize(60123, FixtureId, "fixture", "synthetic-only"));
    if (payload.Length is < 1 or > 4096) throw new InvalidDataException("Invalid fixture frame length");
    byte[] header = new byte[4];
    BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
    await channel.WriteAsync(header.AsMemory(), ct);
    await channel.WriteAsync(payload.AsMemory(), ct);
    if (await channel.ReadAsync(reply.AsMemory(), ct) == 0 || !isCurrent()) return Result.Aborted;
    return reply[0] switch { 0x59 => Result.TestSaved, 0x4e => Result.Rejected, _ => Result.Aborted };
   } catch (IOException) { return Result.Aborted; }
     catch (OperationCanceledException) { return Result.Aborted; }
   finally { gate.Cancel(); }
  }
 }
}