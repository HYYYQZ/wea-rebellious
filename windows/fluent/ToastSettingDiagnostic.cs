using System;

namespace Wea.App;

// Diagnostic reads must never prevent the actual Toast submission.
internal static class ToastSettingDiagnostic
{
    internal static string Read(Func<string> getter, out string error)
    {
        try { error = "none"; return getter(); }
        catch (Exception exception)
        {
            error = "0x" + unchecked((uint)exception.HResult).ToString("X8");
            return "unavailable";
        }
    }

    internal static void ReadThenShow(Func<string> getter, Action<string> show, out string error)
    {
        string setting = Read(getter, out error);
        show(setting); // Show failures propagate to the business processor.
    }
}
