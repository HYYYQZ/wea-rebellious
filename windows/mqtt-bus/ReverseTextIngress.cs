using System.Buffers.Binary;
using System.Text;

namespace Wea.MqttBus;

// The broker consumes this route locally, never forwarding or retaining clipboard data.
internal sealed class ReverseTextIngress(ClipboardSubscriptionReceipt peer, Guid epoch, long generation, Func<string, Task<bool>> receive)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly object gate = new();
    private readonly long deadline = Environment.TickCount64 + 45000;
    internal long Generation { get; } = generation;
    private ulong lastSequence;
    private bool revoked;
    internal ClipboardSubscriptionReceipt Peer { get; } = peer;
    internal static string Topic(string device) => $"wea/clipboard/{device}/to-host/text";
    internal void Revoke() { lock (gate) revoked = true; }

    internal Task<bool> AcceptAsync(ArraySegment<byte> payload, Func<bool> current)
    {
        if (payload.Count <= 24 || payload.Count > 24 + 65536) return Task.FromResult(false);
        var bytes = payload.AsSpan();
        if (new Guid(bytes[..16], bigEndian: true) != epoch) return Task.FromResult(false);
        ulong sequence = BinaryPrimitives.ReadUInt64BigEndian(bytes[16..24]);
        string text;
        try { text = Utf8.GetString(bytes[24..]); }
        catch (DecoderFallbackException) { return Task.FromResult(false); }
        if (text.Contains('\0')) return Task.FromResult(false);
        lock (gate)
        {
            if (revoked || epoch == Guid.Empty || Environment.TickCount64 >= deadline || sequence <= lastSequence || !current()) return Task.FromResult(false);
            lastSequence = sequence;
        }
        return receive(text);
    }
}