using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Wea.App;

internal sealed record WindowsPairingResetResult(
    int DeletedCredentials, int MissingCredentials, int FailedCredentials,
    bool HintRemoved, bool HintFailed, bool Blocked);

internal static class WindowsPairingReset
{
    internal static WindowsPairingResetResult Clear(IEnumerable<Guid> registeredProfileIds, Func<bool> canReset)
    {
        ArgumentNullException.ThrowIfNull(registeredProfileIds);
        ArgumentNullException.ThrowIfNull(canReset);
        var ids = registeredProfileIds.Where(id => id != Guid.Empty).Distinct().ToArray();
        if (!canReset()) return new(0, 0, 0, false, false, true);
        if (ids.Length == 0) return new(0, 0, 0, false, false, false);
        // One bounded interprocess acquisition for the whole exact-target batch.
        return ProtectedMqttBusCredentialStore.UseDeviceCredentialDeletion(deleteCredential =>
            ClearCore(ids, canReset,
#if WEA_Z2R_TEST
                _ => false, // Isolated build must not clear ordinary WEA's hint.
#else
                targets => RemoveMatchingHint(UsbResumeHint.PathForCurrentUser(), targets),
#endif
                deleteCredential));
    }

    internal static WindowsPairingResetResult ClearCore(IEnumerable<Guid> registeredProfileIds, Func<bool> canReset,
        Func<IReadOnlySet<Guid>, bool> removeHint, Func<Guid, bool> deleteCredential)
    {
        ArgumentNullException.ThrowIfNull(registeredProfileIds);
        ArgumentNullException.ThrowIfNull(canReset);
        ArgumentNullException.ThrowIfNull(removeHint);
        ArgumentNullException.ThrowIfNull(deleteCredential);
        var ids = registeredProfileIds.Where(id => id != Guid.Empty).ToHashSet();
        if (!canReset()) return new(0, 0, 0, false, false, true);
        if (ids.Count == 0) return new(0, 0, 0, false, false, false);

        bool hintRemoved = false, hintFailed = false;
        int deleted = 0, missing = 0, failed = 0;
        try { hintRemoved = removeHint(ids); }
        catch (Exception error) when (ExpectedStoreFailure(error)) { hintFailed = true; }

        foreach (var id in ids)
        {
            if (!canReset()) return new(deleted, missing, failed, hintRemoved, hintFailed, true);
            try { if (deleteCredential(id)) deleted++; else missing++; }
            catch (Exception error) when (ExpectedStoreFailure(error)) { failed++; }
        }
        return new(deleted, missing, failed, hintRemoved, hintFailed, false);
    }

    private static bool ExpectedStoreFailure(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception or TimeoutException;

    internal static bool RemoveMatchingHint(string path, IReadOnlySet<Guid> ids)
    {
        const uint readAndDelete = 0x80010000; // GENERIC_READ | DELETE
        const uint shareRead = 1;
        const uint openExisting = 3;
        const uint openReparsePoint = 0x00200000;
        using var handle = OpenFile(path, readAndDelete, shareRead, IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            if (error is 2 or 3) return false;
            throw new Win32Exception(error, "Could not open the local USB recovery hint.");
        }
        using var input = new FileStream(handle, FileAccess.Read);
        // USB resume v1 consists of a 16-byte profile ID and a 32-byte digest.
        // Do not read the digest. Unrecognized files are never deleted.
        if (input.Length != 48) throw new InvalidDataException("The local USB recovery hint has an unrecognized format.");
        Span<byte> id = stackalloc byte[16];
        input.ReadExactly(id);
        if (!ids.Contains(new Guid(id))) return false;
        // Delete the same open, exclusively protected file that was inspected;
        // never reopen a path that another WEA instance could replace.
        int removeOnClose = 1;
        if (!SetFileInformationByHandle(handle, 4, ref removeOnClose, sizeof(int)))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not revoke the local USB recovery hint.");
        return true;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenFile(string path, uint access, uint share, IntPtr security,
        uint creationDisposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, ref int value, uint size);
}
