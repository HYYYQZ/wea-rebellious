using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Wea.Fluent;

internal static class AppWindowIcon
{
    const uint WmSetIcon = 0x0080;
    const uint AbortIfHung = 0x0002;

    // Cosmetic only. Operate exclusively on the window of the child we just
    // started, and never close or otherwise control that process.
    internal static void Apply(Process child, string title, byte[] png)
    {
        if (string.IsNullOrEmpty(title) || png == null || png.Length < 24 || png.Length > 262144)
        {
            child.Dispose();
            return;
        }
        _ = Task.Run(async () =>
        {
            IntPtr small = IntPtr.Zero, large = IntPtr.Zero;
            try
            {
                for (int attempt = 0; attempt < 60 && !child.HasExited; attempt++)
                {
                    child.Refresh();
                    IntPtr window = child.MainWindowHandle;
                    if (window != IntPtr.Zero && child.MainWindowTitle == title &&
                        GetWindowThreadProcessId(window, out uint pid) != 0 && pid == (uint)child.Id)
                    {
                        using var stream = new MemoryStream(png, writable: false);
                        using var image = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: true);
                        if (image.Width < 1 || image.Height < 1 || image.Width > 2048 || image.Height > 2048) return;
                        int dpi = (int)GetDpiForWindow(window);
                        int size = Math.Clamp((dpi > 0 ? dpi : 96) * 16 / 96, 16, 64);
                        using var smallBitmap = new Bitmap(image, size, size);
                        using var largeBitmap = new Bitmap(image, size * 2, size * 2);
                        small = smallBitmap.GetHicon();
                        large = largeBitmap.GetHicon();
                        if (GetWindowThreadProcessId(window, out pid) == 0 || pid != (uint)child.Id) return;
                        SendMessageTimeout(window, WmSetIcon, UIntPtr.Zero, small, AbortIfHung, 250, out _);
                        SendMessageTimeout(window, WmSetIcon, (UIntPtr)1, large, AbortIfHung, 250, out _);
                        await child.WaitForExitAsync().ConfigureAwait(false);
                        return;
                    }
                    await Task.Delay(150).ConfigureAwait(false);
                }
            }
            catch (Exception) { /* Keep the scrcpy icon if visual decoration fails. */ }
            finally
            {
                if (small != IntPtr.Zero) DestroyIcon(small);
                if (large != IntPtr.Zero) DestroyIcon(large);
                child.Dispose();
            }
        });
    }

    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")] static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam, uint flags, uint timeout, out UIntPtr result);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
}
