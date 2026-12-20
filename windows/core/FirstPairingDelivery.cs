using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Wea.Core;

internal static class FirstPairingDelivery
{
    internal enum Result { NotDelivered, Saved, Rejected, ReceiptUnknown, DesktopConflict }

    // Only call for the newly pinned, mutually authenticated session.
    internal static async Task<Result> ExchangeAsync(SslStream tls, Guid id,
        Func<bool> isCurrent, Func<byte[]> buildPayload, CancellationToken ct, Func<Guid, byte[]> buildAdditionalPayload = null)
    {
        if (!tls.IsAuthenticated || !tls.IsEncrypted || !tls.IsMutuallyAuthenticated || ((id == Guid.Empty) == (buildAdditionalPayload == null)))
            throw new InvalidOperationException("Verified pairing session required");
        bool possiblyDelivered = false;
        try
        {
            if (!isCurrent()) return Result.NotDelivered;
            await tls.WriteAsync(Encoding.ASCII.GetBytes(buildAdditionalPayload == null ? "S" + id.ToString("D") : "E").AsMemory(), ct);
            var marker = new byte[1];
            if (await tls.ReadAsync(marker.AsMemory(), ct) != 1 || marker[0] != 0x41 || !isCurrent())
                return Result.NotDelivered;
            if (buildAdditionalPayload != null)
            {
                var identity = new byte[36];
                await tls.ReadExactlyAsync(identity.AsMemory(), ct);
                var canonical = Encoding.ASCII.GetString(identity);
                if (!Guid.TryParseExact(canonical, "D", out id) || id == Guid.Empty ||
                    id.ToString("D") != canonical || !isCurrent()) return Result.NotDelivered;
            }
            byte[] payload = buildAdditionalPayload == null ? buildPayload() : buildAdditionalPayload(id);
            try
            {
                if (payload == null || payload.Length is < 1 or > 4096)
                    throw new InvalidDataException("Invalid configuration length");
                if (!isCurrent()) return Result.NotDelivered;
                var frame = new byte[4 + payload.Length];
                try
                {
                    BinaryPrimitives.WriteInt32BigEndian(frame, payload.Length);
                    payload.CopyTo(frame, 4);
                    possiblyDelivered = true;
                    await tls.WriteAsync(frame.AsMemory(), ct);
                }
                finally { CryptographicOperations.ZeroMemory(frame); }
            }
            finally { if (payload != null) CryptographicOperations.ZeroMemory(payload); }

            if (await tls.ReadAsync(marker.AsMemory(), ct) != 1 || !isCurrent()) return Result.ReceiptUnknown;
            return marker[0] switch { 0x59 => Result.Saved, 0x4e => Result.Rejected, 0x43 when buildAdditionalPayload != null => Result.DesktopConflict, _ => Result.ReceiptUnknown };
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
        {
            return possiblyDelivered ? Result.ReceiptUnknown : Result.NotDelivered;
        }
    }
}
