using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Wea.App;

internal enum PackageChange { Install, Update, Uninstall, KeepData, RemovePreinstalled, RestorePreinstalled }
internal sealed record ManagedAndroidPackage(string Name, bool Installed, bool System, bool Disabled);

internal static class AndroidPackageActions
{
    internal const string CurrentUser = "am get-current-user";
    internal const string ListInstalled = "pm list packages --user 0";
    internal const string ListSystem = "pm list packages -s -u --user 0";
    internal const string ListDisabled = "pm list packages -d --user 0";
    internal const long MaximumApkBytes = 1024L * 1024 * 1024;
    private static readonly Regex Package = new(@"^(?:android|[a-zA-Z][a-zA-Z0-9_]*(?:\.[a-zA-Z][a-zA-Z0-9_]*)+)\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex ErrorCode = new(@"\b(?:INSTALL|DELETE)_(?:FAILED|PARSE_FAILED)_[A-Z0-9_]{1,64}\b",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // A positive list, not a guess from FLAG_SYSTEM or a vendor prefix.
    // Unclassified OEM components stay visible but cannot be removed here.
    private static readonly HashSet<string> RemovablePreloads = new(StringComparer.Ordinal)
    {
        "com.google.android.apps.tachyon", "com.google.android.videos",
        "com.google.android.apps.youtube.music", "com.google.android.youtube",
        "com.google.android.apps.photos", "com.google.android.keep"
    };

    internal static bool IsPackage(string text) => text != null && text.Length <= 255 && Package.IsMatch(text);

    internal static HashSet<string> ParsePackages(string output)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (string raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (!line.StartsWith("package:", StringComparison.Ordinal) || !IsPackage(line[8..]))
                throw new InvalidDataException("Malformed Android package list.");
            if (!set.Add(line[8..]) || set.Count > 6000) throw new InvalidDataException("Invalid Android package list size.");
        }
        return set;
    }

    internal static List<ManagedAndroidPackage> GetCatalog(Func<string,string> read)
    {
        var installed = ParsePackages(read(ListInstalled));
        var system = ParsePackages(read(ListSystem));
        var disabled = ParsePackages(read(ListDisabled));
        if (!disabled.IsSubsetOf(installed)) throw new InvalidDataException("Android package state changed during read.");
        return installed.Union(system).OrderBy(x=>x,StringComparer.OrdinalIgnoreCase)
            .Select(p => new ManagedAndroidPackage(p, installed.Contains(p), system.Contains(p), disabled.Contains(p))).ToList();
    }

    internal static ManagedAndroidPackage Recheck(string name, Func<string,string> read)
    {
        if (!IsPackage(name)) throw new ArgumentException("Invalid Android package name.", nameof(name));
        bool installed = ParsePackages(read(ListInstalled + " " + name)).Contains(name);
        bool system = ParsePackages(read(ListSystem + " " + name)).Contains(name);
        return new(name, installed, system, false);
    }

    internal static bool CanChange(ManagedAndroidPackage item, PackageChange change)
    {
        if (item == null || !IsPackage(item.Name) || item.Name == "android" ||
            item.Name == "com.android.shell" || item.Name.StartsWith("org.wea.companion",StringComparison.Ordinal)) return false;
        return change switch
        {
            PackageChange.Uninstall or PackageChange.KeepData => item.Installed && !item.System,
            PackageChange.RemovePreinstalled => item.Installed && item.System && RemovablePreloads.Contains(item.Name),
            PackageChange.RestorePreinstalled => !item.Installed && item.System && RemovablePreloads.Contains(item.Name),
            _ => false
        };
    }

    internal static PackageChange[] OfferedChanges(ManagedAndroidPackage status) =>
        new[]{PackageChange.Uninstall,PackageChange.KeepData,PackageChange.RemovePreinstalled,PackageChange.RestorePreinstalled}
            .Where(change=>CanChange(status,change)).ToArray();

    internal static string PackageCommand(ManagedAndroidPackage current, PackageChange change)
    {
        if (!CanChange(current, change)) throw new InvalidOperationException("The package is protected or its state has changed.");
        return change switch
        {
            PackageChange.KeepData => "pm uninstall -k --user 0 " + current.Name,
            PackageChange.RestorePreinstalled => "cmd package install-existing --user 0 " + current.Name,
            _ => "pm uninstall --user 0 " + current.Name
        };
    }

    internal static string InstallCommand(PackageChange change, long size)
    {
        if (change is not (PackageChange.Install or PackageChange.Update) || size < 1 || size > MaximumApkBytes)
            throw new ArgumentOutOfRangeException(nameof(size));
        return "cmd package install " + (change == PackageChange.Install ? "-R" : "-r") +
            " --user 0 -S " + size.ToString(CultureInfo.InvariantCulture) + " -";
    }

    internal static bool HasSuccessReceipt(PackageChange change, string name, int code, string stdout)
    {
        if (code != 0 || String.IsNullOrWhiteSpace(stdout)) return false;
        var text = stdout.Trim();
        return change == PackageChange.RestorePreinstalled
            ? text == "Package " + name + " installed for user: 0"
            : text == "Success";
    }

    internal static string FailureCode(string stdout, string stderr)
    {
        var m = ErrorCode.Match(stdout + "\n" + stderr);
        return m.Success ? m.Value : null;
    }
}
