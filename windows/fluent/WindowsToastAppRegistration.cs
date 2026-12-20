using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Wea.App;

/// <summary>Creates or removes only WEA's current-user Toast identity shortcut.</summary>
internal static class WindowsToastAppRegistration
{
#if WEA_Z2R_TEST
    internal const string AppUserModelId = "HY.WEA.Z2RTest.MqttNotificationBridge";
    private const string ShortcutName = "牛马共鸣（Z2R 测试）.lnk";
    private const string LegacyShortcutName = "WEA-Z2R-Test-MQTT-Notifications.lnk";
#else
    internal const string AppUserModelId = "HY.WEA.MqttNotificationBridge";
    private const string ShortcutName = "牛马共鸣.lnk";
    private const string LegacyShortcutName = "WEA-MQTT-Synthetic-Notifications.lnk";
#endif
    internal const string TrayIconFileName = "tray-niuma.ico";
    private static string LegacyShortcutPath => Path.Combine(Path.GetDirectoryName(ShortcutPath), LegacyShortcutName);
    private static readonly Guid AppUserModelIdKey = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
    private static readonly PropertyKey AppUserModelIdProperty = new(AppUserModelIdKey, 5);

    internal static string ShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", ShortcutName);

    internal static bool IsCurrentUserRegistered()
    {
        string path = ShortcutPath;
        var state = ClassifyShortcut(path);
        if (state == WindowsToastShortcutPolicy.ExistingShortcutState.Missing)
        {
            EnsureLegacyShortcutCanMigrate();
            return false;
        }
        if (state == WindowsToastShortcutPolicy.ExistingShortcutState.Conflict)
            throw new InvalidOperationException("开始菜单里的同名快捷方式不是牛马通知入口，未覆盖。");
        return state == WindowsToastShortcutPolicy.ExistingShortcutState.WEA;
    }

    private static bool EnsureLegacyShortcutCanMigrate()
    {
        string legacy = LegacyShortcutPath;
        var state = ClassifyShortcut(legacy);
        if (state == WindowsToastShortcutPolicy.ExistingShortcutState.Conflict)
            throw new IOException("检测到旧 Toast 快捷方式，但它不属于当前目录的 WEA.exe。请从旧版注销该快捷方式，或将新版解压到原目录。");
        return state is WindowsToastShortcutPolicy.ExistingShortcutState.WEA or WindowsToastShortcutPolicy.ExistingShortcutState.PreviousWEA;
    }

    // Explicit Enable/registration may atomically update its own older link.
    // A status query never changes a Start-menu shortcut.
    internal static bool RegisterCurrentUser()
    {
        string destination = ShortcutPath;
        var existing = ClassifyShortcut(destination);
        if (existing == WindowsToastShortcutPolicy.ExistingShortcutState.WEA) return false;
        if (existing == WindowsToastShortcutPolicy.ExistingShortcutState.Conflict)
            throw new IOException("开始菜单里的同名快捷方式不是牛马通知入口，未覆盖。");

        bool replacing = existing == WindowsToastShortcutPolicy.ExistingShortcutState.PreviousWEA;
        bool migrateLegacy = !replacing && EnsureLegacyShortcutCanMigrate();
        string directory = Path.GetDirectoryName(destination);
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, ".wea-toast-" + Guid.NewGuid().ToString("N") + ".lnk");
        object native = null;
        PropVariant appId = default;
        try
        {
            native = new ShellLinkClass();
            var link = (IShellLinkW)native;
            string executable = CurrentExecutable();
            link.SetPath(executable);
            link.SetWorkingDirectory(Path.GetDirectoryName(executable));
            link.SetDescription("牛马共鸣");
            string icon = Path.Combine(Path.GetDirectoryName(executable), TrayIconFileName);
            if (!File.Exists(icon)) throw new FileNotFoundException("缺少托盘图标，请完整解压 WEA。", icon);
            link.SetIconLocation(icon, 0);
            appId = PropVariant.FromString(AppUserModelId);
            var properties = (IPropertyStore)native;
            var propertyKey = AppUserModelIdProperty;
            properties.SetValue(ref propertyKey, ref appId);
            properties.Commit();
            ((IPersistFile)native).Save(temporary, true);
            if (!File.Exists(temporary)) throw new IOException("Windows 未能保存 Toast 身份快捷方式。");
            if (replacing)
            {
                var ready = ClassifyShortcut(destination);
                if (ready == WindowsToastShortcutPolicy.ExistingShortcutState.WEA) return false;
                if (ready != WindowsToastShortcutPolicy.ExistingShortcutState.PreviousWEA)
                    throw new IOException("快捷方式在注册期间变了，未覆盖。");
                File.Replace(temporary, destination, null);
                return true;
            }
            if (migrateLegacy)
            {
                // Move only a verified same-EXE/same-AUMID link outside the
                // shell's .lnk scan; restore it if the new name could not be installed.
                if (!EnsureLegacyShortcutCanMigrate())
                    throw new IOException("旧 Toast 快捷方式在注册期间已变化，未修改。");
                string backup = Path.Combine(directory, ".wea-toast-" + Guid.NewGuid().ToString("N") + ".bak");
                File.Move(LegacyShortcutPath, backup, false);
                try { File.Move(temporary, destination, false); }
                catch
                {
                    if (!File.Exists(LegacyShortcutPath)) File.Move(backup, LegacyShortcutPath, false);
                    throw;
                }
                File.Delete(backup);
                return true;
            }
            try { File.Move(temporary, destination, false); }
            catch (IOException) when (File.Exists(destination) &&
                WindowsToastShortcutPolicy.ClassifyExistingShortcut(true, Directory.Exists(destination), MatchesCurrentApplication(destination)) == WindowsToastShortcutPolicy.ExistingShortcutState.WEA) { return false; }
            return true;
        }
        finally
        {
            try { PropVariant.Clear(ref appId); }
            finally
            {
                try { Release(native); }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
        }
    }

    // Removes only a link whose target and AUMID still match this exact WEA build.
    internal static bool UnregisterCurrentUser()
    {
        string path = ShortcutPath;
        if (!File.Exists(path))
        {
            if (!EnsureLegacyShortcutCanMigrate()) return false;
            path = LegacyShortcutPath;
        }
        if (!MatchesCurrentApplication(path))
            throw new IOException("快捷方式目标或 AUMID 已变化；为避免删除其他内容，未清理。");
        File.Delete(path);
        return true;
    }

    // Ordinary per-app link only: no Toast AUMID, registration or overwrite.
    internal static string SavePlainAppShortcut(string directory,string label,WindowsShortcutRequest request,string iconPath=null)
    {
        if (!Path.IsPathFullyQualified(directory)||!Directory.Exists(directory)||
            request==null||WindowsShortcutRequest.Parse(request.Arguments.Split(' '))==null)
            throw new ArgumentException("Invalid shortcut destination or application.");
        string target=CurrentExecutable();
        string stem=WindowsShortcutRequest.FileStem(label,request.Package);
        string temporary=Path.Combine(directory,".wea-"+Guid.NewGuid().ToString("N")+".lnk");
        object native=null;
        try
        {
            native=new ShellLinkClass();
            var link=(IShellLinkW)native;
            link.SetPath(target);
            link.SetWorkingDirectory(Path.GetDirectoryName(target));
            link.SetArguments(request.Arguments);
            link.SetDescription("WEA · Android App");
            link.SetIconLocation(File.Exists(iconPath)?iconPath:target,0);
            ((IPersistFile)native).Save(temporary,false);
            for(int i=1;i<=20;i++)
            {
                string name=stem+(i==1?"":" ("+i+")")+".lnk";
                string destination=Path.Combine(directory,name);
                try { File.Move(temporary,destination,overwrite:false);return destination; }
                catch(IOException) when(File.Exists(destination)) {}
            }
            throw new IOException("No available name for Windows shortcut.");
        }
        finally
        {
            Release(native);
            if(File.Exists(temporary))File.Delete(temporary);
        }
    }

    private static bool MatchesCurrentApplication(string path) =>
        ClassifyShortcut(path) == WindowsToastShortcutPolicy.ExistingShortcutState.WEA;

    private static WindowsToastShortcutPolicy.ExistingShortcutState ClassifyShortcut(string path)
    {
        bool file = File.Exists(path), directory = Directory.Exists(path);
        if (!file || directory || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            return WindowsToastShortcutPolicy.ClassifyExistingShortcut(file, directory, false);
        object native = null;
        PropVariant value = default;
        try
        {
            native = new ShellLinkClass();
            ((IPersistFile)native).Load(path, 0);
            var link = (IShellLinkW)native;
            var target = new StringBuilder(32768);
            link.GetPath(target, target.Capacity, IntPtr.Zero, 4);
            var arguments = new StringBuilder(4096);
            link.GetArguments(arguments, arguments.Capacity);
            var properties = (IPropertyStore)native;
            var propertyKey = AppUserModelIdProperty;
            properties.GetValue(ref propertyKey, out value);
            string executable = target.ToString();
            bool known = WindowsToastShortcutPolicy.RecognizesWeaToastLink(executable, arguments.ToString(),
                value.VariantType == 31 ? value.ReadString() : null, AppUserModelId);
            return WindowsToastShortcutPolicy.ClassifyExistingShortcut(true, false,
                known && PathEquals(executable, CurrentExecutable()), known);
        }
        finally
        {
            try { PropVariant.Clear(ref value); }
            finally { Release(native); }
        }
    }

    private static string CurrentExecutable()
    {
        string path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "WEA.exe"));
        if (!File.Exists(path)) throw new FileNotFoundException("当前目录中未找到 WEA.exe。", path);
        return path;
    }

    private static bool PathEquals(string left, string right)
    {
        if (String.IsNullOrWhiteSpace(left)) return false;
        return StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(left), Path.GetFullPath(right));
    }

    private static void Release(object value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PropertyKey(Guid formatId, int propertyId)
    {
        public readonly Guid FormatId = formatId;
        public readonly int PropertyId = propertyId;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort VariantType;
        [FieldOffset(8)] private IntPtr pointer;

        public static PropVariant FromString(string value) => new() { VariantType = 31, pointer = Marshal.StringToCoTaskMemUni(value) };
        public readonly string ReadString() => pointer == IntPtr.Zero ? null : Marshal.PtrToStringUni(pointer);
        public static void Clear(ref PropVariant value) { int result = PropVariantClear(ref value); if (result < 0) Marshal.ThrowExceptionForHR(result); }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046"), ClassInterface(ClassInterfaceType.None)]
    private sealed class ShellLinkClass { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int maxPath, IntPtr findData, uint flags);
        void GetIDList(out IntPtr itemIdList);
        void SetIDList(IntPtr itemIdList);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int maxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder directory, int maxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int maxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int showCommand);
        void SetShowCmd(int showCommand);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder iconPath, int maxPath, out int iconIndex);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int iconIndex);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
        void SetValue(ref PropertyKey key, ref PropVariant value);
        void Commit();
    }

    [ComImport, Guid("0000010B-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid classId);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string fileName, uint mode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string fileName, [MarshalAs(UnmanagedType.Bool)] bool remember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string fileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string fileName);
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);
}
