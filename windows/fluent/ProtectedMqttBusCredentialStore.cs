using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Wea.MqttBus;

namespace Wea.App;

/// <summary>
/// Stores only synthetic MQTT bridge credentials in the current Windows user's
/// Credential Manager. Host and device records are separate and never logged.
/// </summary>
internal static class ProtectedMqttBusCredentialStore
{
#if WEA_Z2R_TEST
    private const string HostTargetName = "WEA/Z2RTest/MqttBus/SyntheticBusiness/host/v1";
    private const string DeviceTargetPrefix = "WEA/Z2RTest/MqttBus/SyntheticBusiness/device/v1/";
    private const string MutexName = "Local\\WEA.Z2RTest.MqttBus.SyntheticBusinessCredentials.v1";
#else
    private const string HostTargetName = "WEA/MqttBus/SyntheticBusiness/host/v1";
    private const string DeviceTargetPrefix = "WEA/MqttBus/SyntheticBusiness/device/v1/";
    private const string MutexName = "Local\\WEA.MqttBus.SyntheticBusinessCredentials.v1";
#endif
    private const string HostPrincipalId = "wea-host";
    private const uint GenericCredential = 1;
    private const uint PersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;
    // Keep well below the generic Credential Manager blob limit.
    private const int MaximumCredentialBytes = 2048;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal sealed class Snapshot
    {
        private readonly CredentialRecord host;
        private readonly CredentialRecord device;
        internal Snapshot(CredentialRecord host, CredentialRecord device)
        {
            this.host = host;
            this.device = device;
        }

        public IReadOnlyList<MqttBusCredentialBinding> Bindings => new[]
        {
            new MqttBusCredentialBinding(HostPrincipalId, MqttBusPrincipalKind.Host, host.UserName, host.Password),
            new MqttBusCredentialBinding(device.PrincipalId, MqttBusPrincipalKind.Device, device.UserName, device.Password)
        };

        public MqttBusClientCredentials CreateHostClient() => new(HostPrincipalId, host.UserName, host.Password);

        public MqttBusClientCredentials CreateDeviceClient(Guid deviceId)
        {
            if (deviceId == Guid.Empty || !StringComparer.Ordinal.Equals(device.PrincipalId, deviceId.ToString("D")))
                throw new KeyNotFoundException("No synthetic MQTT credentials are configured for this device.");
            return new MqttBusClientCredentials(device.PrincipalId, device.UserName, device.Password);
        }

        public bool HasDevice(Guid deviceId) => deviceId != Guid.Empty && StringComparer.Ordinal.Equals(device.PrincipalId, deviceId.ToString("D"));
        public override string ToString() => "ProtectedMqttBusCredentialSnapshot([redacted])";
    }

    internal sealed class CredentialRecord
    {
        public int Version { get; set; }
        public string PrincipalId { get; set; }
        public string UserName { get; set; }
        public string Password { get; set; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        [MarshalAs(UnmanagedType.LPWStr)] public string TargetName;
        [MarshalAs(UnmanagedType.LPWStr)] public string Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        [MarshalAs(UnmanagedType.LPWStr)] public string TargetAlias;
        [MarshalAs(UnmanagedType.LPWStr)] public string UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref NativeCredential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree", SetLastError = false)]
    private static extern void CredFree(IntPtr buffer);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    private static string DeviceCredentialTarget(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("A registered device is required.", nameof(id));
        return DeviceTargetPrefix + id.ToString("D");
    }

    internal static bool HasDeviceCredential(Guid id)
    {
        // The native read owns and immediately disposes the buffer. Do not
        // marshal or decode the blob just to determine whether the key exists.
        if (CredRead(DeviceCredentialTarget(id), GenericCredential, 0, out var credential))
        {
            CredFree(credential);
            return true;
        }
        int error = Marshal.GetLastWin32Error();
        if (error == ErrorNotFound) return false;
        throw new Win32Exception(error, "Could not verify the device credential.");
    }

    internal static T UseDeviceCredentialDeletion<T>(Func<Func<Guid, bool>, T> run)
    {
        using var mutex = new Mutex(false, MutexName);
        bool acquired;
        try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) throw new TimeoutException("Could not acquire the device credential store.");
        try { return run(DeleteDeviceCredential); }
        finally { mutex.ReleaseMutex(); }
    }

    private static bool DeleteDeviceCredential(Guid id)
    {
        bool pending = false;
#if WEA_MULTI_DESKTOP_PREVIEW
        pending = DeleteTarget(PendingDesktopTarget(id));
#endif
        return DeleteTarget(DeviceCredentialTarget(id)) || pending;
    }

    private static bool DeleteTarget(string target)
    {
        if (CredDelete(target, GenericCredential, 0)) return true;
        int error = Marshal.GetLastWin32Error();
        if (error == ErrorNotFound) return false;
        throw new Win32Exception(error, "Could not delete the device credential.");
    }

    /// <summary>Creates missing host/device credentials, retaining existing secrets.</summary>
    public static Snapshot GetOrCreateForDevice(Guid deviceId)
    {
        if (deviceId == Guid.Empty) throw new ArgumentException("A confirmed logical device identity is required.", nameof(deviceId));
        using var mutex = new Mutex(false, MutexName);
        bool acquired;
        try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) throw new TimeoutException("Timed out while accessing protected synthetic MQTT credentials.");
        try
        {
            var host = ReadRecord(HostTargetName);
            if (host is null)
            {
                host = CreateRecord(HostPrincipalId, "wea-host");
                WriteRecord(HostTargetName, "WEA synthetic MQTT host; current Windows user only.", host);
            }
            Validate(host, HostPrincipalId);

            string devicePrincipalId = deviceId.ToString("D");
            string deviceTarget = DeviceTargetPrefix + devicePrincipalId;
            var device = ReadRecord(deviceTarget);
            if (device is null)
            {
                device = CreateRecord(devicePrincipalId, "wea-device");
                WriteRecord(deviceTarget, "WEA synthetic MQTT device; current Windows user only.", device);
            }
            Validate(device, devicePrincipalId);
            if (StringComparer.Ordinal.Equals(host.UserName, device.UserName))
                throw new InvalidDataException("Protected synthetic MQTT credentials have duplicate user names.");
            return new Snapshot(host, device);
        }
        finally { mutex.ReleaseMutex(); }
    }

#if WEA_MULTI_DESKTOP_PREVIEW
    private static string PendingDesktopTarget(Guid id) => DeviceCredentialTarget(id) + "/pending-desktop-v2";
    private static bool SameRecord(CredentialRecord a, CredentialRecord b) =>
        a.PrincipalId == b.PrincipalId && a.UserName == b.UserName && a.Password == b.Password;

    // The TLS callback invokes this only after mobile consent; retries retain the exact random secret.
    internal static MqttBusClientCredentials ReserveAdditionalDesktop(Guid id)
    {
        return WithDesktopStore(() => {
            string principal = id.ToString("D");
            var active = ReadRecord(DeviceCredentialTarget(id));
            var pending = ReadRecord(PendingDesktopTarget(id));
            if (active != null && (pending == null || !SameRecord(active, pending)))
                throw new InvalidOperationException("Existing paired credentials were not replaced.");
            if (pending == null) {
                pending = CreateRecord(principal, "wea-device");
                WriteRecord(PendingDesktopTarget(id), "WEA pending desktop enrollment.", pending);
            }
            Validate(pending, principal);
            return new MqttBusClientCredentials(principal, pending.UserName, pending.Password);
        });
    }

    internal static void ConfirmAdditionalDesktop(Guid id)
    {
        WithDesktopStore(() => {
            string principal = id.ToString("D");
            var pending = ReadRecord(PendingDesktopTarget(id)) ?? throw new InvalidOperationException("Pending enrollment is missing.");
            Validate(pending, principal);
            var active = ReadRecord(DeviceCredentialTarget(id));
            if (active != null && !SameRecord(active, pending))
                throw new InvalidOperationException("Existing paired credentials were not replaced.");
            if (active == null)
                WriteRecord(DeviceCredentialTarget(id), "WEA paired device; current Windows user only.", pending);
            var host = ReadRecord(HostTargetName);
            if (host == null)
                WriteRecord(HostTargetName, "WEA MQTT host; current Windows user only.", CreateRecord(HostPrincipalId, "wea-host"));
            else Validate(host, HostPrincipalId);
            return true;
        });
    }

    internal static void ForgetConfirmedDesktopReservation(Guid id) => WithDesktopStore(() => {
        var active = ReadRecord(DeviceCredentialTarget(id));
        var pending = ReadRecord(PendingDesktopTarget(id));
        if (active != null && pending != null && SameRecord(active, pending))
            _ = CredDelete(PendingDesktopTarget(id), GenericCredential, 0);
        return true;
    });

    private static T WithDesktopStore<T>(Func<T> action)
    {
        using var mutex = new Mutex(false, MutexName);
        bool acquired;
        try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) throw new TimeoutException("Device credential store is busy.");
        try { return action(); }
        finally { mutex.ReleaseMutex(); }
    }
#endif
    public static Snapshot ReadRequired(Guid deviceId)
    {
        if (deviceId == Guid.Empty) throw new ArgumentException("A confirmed logical device identity is required.", nameof(deviceId));
        string devicePrincipalId = deviceId.ToString("D");
        var host = ReadRecord(HostTargetName) ?? throw new InvalidOperationException("Protected synthetic MQTT host credentials are not configured.");
        var device = ReadRecord(DeviceTargetPrefix + devicePrincipalId) ?? throw new InvalidOperationException("Protected synthetic MQTT credentials are not configured for the selected device.");
        Validate(host, HostPrincipalId);
        Validate(device, devicePrincipalId);
        if (StringComparer.Ordinal.Equals(host.UserName, device.UserName)) throw new InvalidDataException("Protected synthetic MQTT credentials have duplicate user names.");
        return new Snapshot(host, device);
    }

    private static CredentialRecord CreateRecord(string principalId, string prefix) => new()
    {
        Version = 1,
        PrincipalId = principalId,
        UserName = prefix + "-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant(),
        Password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant()
    };

    private static CredentialRecord ReadRecord(string target)
    {
        if (!CredRead(target, GenericCredential, 0, out var pointer))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound) return null;
            throw new Win32Exception(error, "Windows Credential Manager could not read a synthetic MQTT credential record.");
        }
        try
        {
            var native = Marshal.PtrToStructure<NativeCredential>(pointer);
            if (native.CredentialBlobSize is 0 or > MaximumCredentialBytes) throw new InvalidDataException("Protected synthetic MQTT credential record has an invalid size.");
            var bytes = new byte[checked((int)native.CredentialBlobSize)];
            try
            {
                Marshal.Copy(native.CredentialBlob, bytes, 0, bytes.Length);
                var value = JsonSerializer.Deserialize<CredentialRecord>(StrictUtf8.GetString(bytes), JsonOptions);
                if (value is null) throw new InvalidDataException("Protected synthetic MQTT credential record is empty.");
                return value;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        finally { CredFree(pointer); }
    }

    private static void WriteRecord(string target, string comment, CredentialRecord record)
    {
        byte[] bytes = StrictUtf8.GetBytes(JsonSerializer.Serialize(record, JsonOptions));
        if (bytes.Length is 0 or > MaximumCredentialBytes)
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new InvalidDataException("Protected synthetic MQTT credential record exceeds the supported size.");
        }
        IntPtr blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var native = new NativeCredential
            {
                Type = GenericCredential,
                TargetName = target,
                Comment = comment,
                CredentialBlobSize = checked((uint)bytes.Length),
                CredentialBlob = blob,
                Persist = PersistLocalMachine,
                UserName = "WEA"
            };
            if (!CredWrite(ref native, 0)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows Credential Manager could not store synthetic MQTT credentials.");
        }
        finally
        {
            Marshal.Copy(new byte[bytes.Length], 0, blob, bytes.Length);
            Marshal.FreeHGlobal(blob);
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static void Validate(CredentialRecord record, string expectedPrincipalId)
    {
        if (record.Version != 1 || !StringComparer.Ordinal.Equals(record.PrincipalId, expectedPrincipalId) ||
            !ValidSecret(record.UserName, 128) || !ValidSecret(record.Password, 512))
            throw new InvalidDataException("Protected synthetic MQTT credential record is incomplete or mismatched.");
    }

    private static bool ValidSecret(string value, int maximum) => !string.IsNullOrWhiteSpace(value) && value.Length <= maximum && !value.Any(char.IsControl);
}
