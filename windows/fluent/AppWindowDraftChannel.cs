#if WEA_LOCAL_DRAFT_PREVIEW
using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Wea.Fluent;

// One stream pair per owned scrcpy child. Never retry after a partial frame or
// an unknown acknowledgment. ACK means queued, not inserted into an editor.
internal sealed class AppWindowDraftChannel(Stream requests, Stream receipts)
{
    internal enum Result { Refused, Queued, Unknown }
    private int busy;
    private bool retired;
    private uint sequence;

    internal Task<Result> SubmitAsync(string draft, Func<bool> current, CancellationToken stop) =>
        ExchangeAsync(AppWindowDraftPayload.Encode(draft), 1, current, stop);
    internal Task<Result> ConfirmAsync(Func<bool> current, CancellationToken stop) =>
        ExchangeAsync(Array.Empty<byte>(), 2, current, stop);
    internal Task<Result> ConfigureReverseAsync(long activation, string pipeName, Func<bool> current, CancellationToken stop)
    {
        if (activation == 0 && pipeName == null)
            return ExchangeAsync(Array.Empty<byte>(), 3, current, stop);
        const string prefix = "wea-reverse-";
        if (activation <= 0 || pipeName == null || pipeName.Length != 44 ||
            !pipeName.StartsWith(prefix, StringComparison.Ordinal))
            return Task.FromResult(Result.Refused);
        for (int i = prefix.Length; i < pipeName.Length; ++i)
        {
            char c = pipeName[i];
            if (c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
                return Task.FromResult(Result.Refused);
        }
        var payload = new byte[52];
        BinaryPrimitives.WriteInt64BigEndian(payload, activation);
        System.Text.Encoding.ASCII.GetBytes(pipeName.AsSpan(), payload.AsSpan(8));
        return ExchangeAsync(payload, 3, current, stop);
    }

    private static ReadOnlySpan<byte> Magic(int command) =>
        command == 3 ? "WEA3"u8 : command == 2 ? "WEA2"u8 : "WEA1"u8;

    private async Task<Result> ExchangeAsync(byte[] bytes, int command, Func<bool> current, CancellationToken stop)
    {
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return Result.Refused;
        try
        {
            if (retired || bytes == null || stop.IsCancellationRequested || !current())
                return Result.Refused;
            if (sequence == uint.MaxValue) { retired = true; return Result.Refused; }
            uint id = ++sequence;
            var frame = new byte[12 + bytes.Length];
            Magic(command).CopyTo(frame);
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4), id);
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(8), bytes.Length);
            bytes.CopyTo(frame, 12);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                if (!current() || deadline.IsCancellationRequested) return Result.Refused;
                await requests.WriteAsync(frame, deadline.Token);
                await requests.FlushAsync(deadline.Token);
                var ack = new byte[9];
                await receipts.ReadExactlyAsync(ack, deadline.Token);
                if (!ack.AsSpan(0, 4).SequenceEqual(Magic(command)) ||
                    BinaryPrimitives.ReadUInt32BigEndian(ack.AsSpan(4, 4)) != id || ack[8] > 1)
                {
                    retired = true;
                    return Result.Unknown;
                }
                return ack[8] == 1 ? Result.Queued : Result.Refused;
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
            {
                retired = true;
                return Result.Unknown;
            }
        }
        finally { Volatile.Write(ref busy, 0); }
    }
}
#endif
