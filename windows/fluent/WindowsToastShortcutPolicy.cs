namespace Wea.App;

internal static class WindowsToastShortcutPolicy
{
    internal enum ExistingShortcutState { Missing, WEA, PreviousWEA, Conflict }

    internal static bool RecognizesWeaToastLink(string target, string arguments, string appId, string expectedAppId) =>
        System.IO.Path.IsPathFullyQualified(target ?? "") &&
        string.Equals(System.IO.Path.GetFileName(target), "WEA.exe", System.StringComparison.OrdinalIgnoreCase) &&
        string.IsNullOrEmpty(arguments) && !string.IsNullOrEmpty(expectedAppId) &&
        string.Equals(appId, expectedAppId, System.StringComparison.Ordinal);

    internal static ExistingShortcutState ClassifyExistingShortcut(bool fileExists, bool directoryExists, bool matchesCurrentApplication, bool knownPreviousApplication = false)
    {
        if (!fileExists && !directoryExists) return ExistingShortcutState.Missing;
        if (!fileExists || directoryExists) return ExistingShortcutState.Conflict;
        if (matchesCurrentApplication) return ExistingShortcutState.WEA;
        return knownPreviousApplication ? ExistingShortcutState.PreviousWEA : ExistingShortcutState.Conflict;
    }
}
