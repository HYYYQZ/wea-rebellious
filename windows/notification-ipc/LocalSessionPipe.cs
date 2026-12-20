using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Wea.Notification.Ipc;

// Experimental server-side authorization primitive only. It does not verify
// the server from the client side, identify the WEA binary, start a service,
// carry notification messages or make this suitable for production.
public static class LocalSessionPipe
{
    private const int TokenSessionId = 12;
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, out int information, int informationLength, out int returnedLength);

    // The service supplies its own SID, an explicitly selected real user SID,
    // and the selected session. No identity is ever taken from pipe payloads.
    public static NamedPipeServerStream Create(string pipeName, SecurityIdentifier serviceSid, SecurityIdentifier userSid)
    {
        ArgumentNullException.ThrowIfNull(serviceSid);
        ArgumentNullException.ThrowIfNull(userSid);
        if (string.IsNullOrEmpty(pipeName) || pipeName.Length > 128 || pipeName.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_'))
            throw new ArgumentException("Invalid pipe name", nameof(pipeName));
        if (IsBroadPrincipal(serviceSid)) throw new ArgumentException("Expected a specific service principal", nameof(serviceSid));
        using (var current = WindowsIdentity.GetCurrent())
        {
            bool ownAccount = current.User != null && current.User.Equals(serviceSid);
            bool ownService = serviceSid.Value.StartsWith("S-1-5-80-", StringComparison.Ordinal) && new WindowsPrincipal(current).IsInRole(serviceSid);
            if (!ownAccount && !ownService) throw new ArgumentException("Service principal is not in the current process token", nameof(serviceSid));
        }
        if (IsBroadPrincipal(userSid) || userSid.IsWellKnown(WellKnownSidType.LocalSystemSid) || userSid.IsWellKnown(WellKnownSidType.LocalServiceSid) || userSid.IsWellKnown(WellKnownSidType.NetworkServiceSid))
            throw new ArgumentException("Expected an individual interactive user SID", nameof(userSid));
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        // A Windows NETWORK token is denied even when it also has an allowed user SID.
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(serviceSid, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(userSid, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 4096, 4096, security, HandleInheritability.None, 0);
    }

    private static bool IsBroadPrincipal(SecurityIdentifier sid) =>
        sid.IsWellKnown(WellKnownSidType.WorldSid) || sid.IsWellKnown(WellKnownSidType.NetworkSid) ||
        sid.IsWellKnown(WellKnownSidType.AnonymousSid) || sid.IsWellKnown(WellKnownSidType.AuthenticatedUserSid) ||
        sid.IsWellKnown(WellKnownSidType.BuiltinUsersSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
        sid.IsWellKnown(WellKnownSidType.BuiltinGuestsSid) || sid.IsWellKnown(WellKnownSidType.InteractiveSid);
    // Transfers ownership of a rejected, canceled or failed pipe to this
    // method, which disposes it before returning/throwing. On success, caller
    // retains ownership. No payload may be exchanged before this succeeds.
    public static async Task<bool> AcceptAuthorizedAsync(NamedPipeServerStream pipe, SecurityIdentifier expectedUser, int expectedSession, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        try
        {
            ArgumentNullException.ThrowIfNull(expectedUser);
            if (expectedSession <= 0) throw new ArgumentOutOfRangeException(nameof(expectedSession));
            await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            if (IsAuthorizedPeer(pipe, expectedUser, expectedSession)) return true;
            pipe.Dispose();
            return false;
        }
        catch { pipe.Dispose(); throw; }
    }
    // Call only after WaitForConnectionAsync, before reading or writing data.
    // Rejects failed impersonation, wrong SID and wrong Windows logon session.
    public static bool IsAuthorizedPeer(NamedPipeServerStream pipe, SecurityIdentifier expectedUser, int expectedSession)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        ArgumentNullException.ThrowIfNull(expectedUser);
        if (expectedSession <= 0 || !pipe.IsConnected) return false;
        try
        {
            bool ok = false;
            pipe.RunAsClient(() =>
            {
                using var identity = WindowsIdentity.GetCurrent(true);
                if (identity?.User is null || !identity.User.Equals(expectedUser)) return;
                if (!GetTokenInformation(identity.AccessToken.DangerousGetHandle(), TokenSessionId, out int actualSession, sizeof(int), out int size) || size != sizeof(int)) return;
                ok = actualSession == expectedSession;
            });
            return ok;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception or System.Security.SecurityException)
        {
            return false;
        }
    }
}
