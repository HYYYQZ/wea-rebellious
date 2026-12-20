#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Wea.Fluent;

#if WEA_LOCAL_DRAFT_PREVIEW
// Read only after the private pipe has authenticated the exact running child.
// One receiver per explicit activation; dispose its stream to revoke blocked reads.
// No clipboard work on the reader thread, and never route these frames to MQTT.
internal static class ScrcpyReversePipe
{
    private const int MaxBytes = 64 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static async Task ReceiveOwnedAsync(AppWindowDraftPipe endpoint, System.Diagnostics.Process child,
        Func<bool> current, Func<ulong, string, Task> receive, CancellationToken stop)
    {
        using var stream = await endpoint.ConnectOwnedStreamAsync(child, current, stop);
        if (stream == null) return;
        await ReadAsync(stream, current, receive, stop).ConfigureAwait(false);
    }

    internal static async Task ReadAsync(Stream source, Func<bool> current, Func<ulong, string, Task> receive,
        CancellationToken stop)
    {
        var header = new byte[16];
        ulong last = 0;
        try
        {
            while (!stop.IsCancellationRequested && current())
            {
                await source.ReadExactlyAsync(header, stop).ConfigureAwait(false);
                if (stop.IsCancellationRequested || !current() || !header.AsSpan(0, 4).SequenceEqual("WEAR"u8)) return;
                ulong sequence = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(4, 8));
                uint length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(12, 4));
                if (sequence <= last || length == 0 || length > MaxBytes) return;
                var bytes = new byte[length];
                try
                {
                    await source.ReadExactlyAsync(bytes, stop).ConfigureAwait(false);
                    if (stop.IsCancellationRequested || !current()) return;
                    var text = Utf8.GetString(bytes);
                    if (text.Contains('\0') || !current()) return;
                    last = sequence;
                    await receive(sequence, text).ConfigureAwait(false);
                }
                finally { Array.Clear(bytes); }
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or DecoderFallbackException)
        {
            // Malformed/expired input, unplug, or disable: stop, no retries or content logging.
        }
    }
}
#endif
