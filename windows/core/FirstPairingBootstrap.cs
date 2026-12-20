using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Wea.Core;

// Public material only. Trust starts at the approved, selected ADB transport.
// This proof binds the one-time offer to the key we will pin for TLS; it is
// not independent attestation of the installed APK.
internal static class FirstPairingBootstrap
{
    private const byte Version = 1;
    private const int BodyLength = 66;
    private static readonly byte[] Domain = Encoding.ASCII.GetBytes("WEA-FIRST-SETUP-ADB-v1\0");

    internal static async Task<byte[]> ExchangeAsync(
        Stream stream, int devicePort, ReadOnlyMemory<byte> hostPin, CancellationToken ct)
    {
        if (devicePort is < 49152 or > 65535) throw new ArgumentOutOfRangeException(nameof(devicePort));
        if (hostPin.Length != 32 || hostPin.ToArray().All(b => b == 0))
            throw new ArgumentException("Invalid host certificate pin", nameof(hostPin));
        ct.ThrowIfCancellationRequested();
        var request = new byte[3 + BodyLength];
        request[0] = Version;
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(1), BodyLength);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(3), (ushort)devicePort);
        RandomNumberGenerator.Fill(request.AsSpan(5, 32));
        hostPin.CopyTo(request.AsMemory(37));
        await stream.WriteAsync(request.AsMemory(), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
        var version = new byte[1];
        await stream.ReadExactlyAsync(version.AsMemory(), ct).ConfigureAwait(false);
        if (version[0] != Version) throw new InvalidDataException("Unsupported phone proof version");
        byte[] certificate = await ReadFieldAsync(stream, 1024, ct).ConfigureAwait(false);
        byte[] signature = await ReadFieldAsync(stream, 80, ct).ConfigureAwait(false);
        var transcript = new byte[Domain.Length + BodyLength];
        Domain.CopyTo(transcript, 0);
        request.AsSpan(3).CopyTo(transcript.AsSpan(Domain.Length));
        byte[] fingerprint;
        try
        {
            using var cert = new X509Certificate2(certificate);
            using var key = cert.GetECDsaPublicKey();
            if (!cert.RawData.AsSpan().SequenceEqual(certificate) ||
                key == null || key.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7" ||
                !key.VerifyData(transcript, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                throw new InvalidDataException("Phone proof does not match this pairing request");
            fingerprint = cert.GetCertHash(HashAlgorithmName.SHA256);
        }
        catch (CryptographicException error)
        {
            throw new InvalidDataException("Invalid phone pairing proof", error);
        }
        ct.ThrowIfCancellationRequested();
        return fingerprint;
    }

    private static async Task<byte[]> ReadFieldAsync(Stream stream, int max, CancellationToken ct)
    {
        var length = new byte[2];
        await stream.ReadExactlyAsync(length.AsMemory(), ct).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadUInt16BigEndian(length);
        if (size == 0 || size > max) throw new InvalidDataException("Invalid phone proof field size");
        var result = new byte[size];
        await stream.ReadExactlyAsync(result.AsMemory(), ct).ConfigureAwait(false);
        return result;
    }
}
