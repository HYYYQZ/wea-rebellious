using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Wea.Core;

namespace Wea.App;

// A discovery hint for the most recently verified USB pairing on this PC.
// No password or ADB transport ID is persisted. This is not authentication.
internal sealed class UsbResumeHint
{
    private const int ProfileBytes = 16;
    private const int DigestBytes = 32;
    private readonly byte[] digest;
    internal Guid ProfileId { get; }

    private UsbResumeHint(Guid profileId, byte[] digest)
    {
        ProfileId = profileId;
        this.digest = digest;
    }

    internal static string PathForCurrentUser() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WEA", "usb-resume-v1.dat");

    private static byte[] Digest(string serial) => SHA256.HashData(Encoding.UTF8.GetBytes(serial));

    internal static UsbResumeHint FromObserved(Guid profileId, string verifiedSerial, string verifiedEpoch,
        IList<AdbDevice> freshInventory, string usbEpoch)
    {
        if (profileId == Guid.Empty || !StringComparer.Ordinal.Equals(verifiedEpoch, usbEpoch) ||
            DeviceConnectionSelection.FindUsbResumeCandidate(freshInventory, verifiedSerial, usbEpoch) == null)
            return null;
        return new UsbResumeHint(profileId, Digest(verifiedSerial));
    }

    internal AdbDevice FindCandidate(IList<AdbDevice> inventory, string usbEpoch)
    {
        if (inventory == null || String.IsNullOrEmpty(usbEpoch)) return null;
        foreach (var device in inventory)
        {
            if (device == null || !StringComparer.Ordinal.Equals(device.TransportId, usbEpoch) ||
                String.IsNullOrEmpty(device.Transport)) continue;
            return CryptographicOperations.FixedTimeEquals(digest, Digest(device.Transport))
                ? DeviceConnectionSelection.FindUsbResumeCandidate(inventory, device.Transport, usbEpoch)
                : null;
        }
        return null;
    }

    internal static UsbResumeHint Load(string path)
    {
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length != ProfileBytes + DigestBytes) return null;
            var bytes = new byte[ProfileBytes + DigestBytes];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1) return null;
            var id = new Guid(bytes.AsSpan(0, ProfileBytes));
            return id == Guid.Empty ? null : new UsbResumeHint(id, bytes.AsSpan(ProfileBytes).ToArray());
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(ProfileId.ToByteArray());
                output.Write(digest);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); }
    }
}
