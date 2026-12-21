using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Wea.Core;

namespace Wea.App;

public partial class MainWindow
{
    [DllImport("user32.dll")] private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardOwner();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    private readonly ClipboardAutoGate clipboardAuto = new(true);
    private HwndSource clipboardAutoSource;
    private DispatcherTimer clipboardAutoTimer;
    private CardNotificationTarget clipboardAutoTarget;
    private MqttPublicBusSession clipboardAutoSession;
    private Guid clipboardAutoPeer;
    private Action<string> clipboardAutoFeedback;
    private bool clipboardAutoStarting;
    private long clipboardAutoRevision;
    private long lastClipboardLimitNotice;
    private const string ClipboardLimitHint = "\u56FE\u7247\u8D85\u9650\uFF1A\u6700\u5927 16 MiB\uFF0C\u5BBD\u9AD8\u5404 4096\uFF0C\u603B\u50CF\u7D20 1600 \u4E07\u3002\u672C\u6B21\u5DF2\u8DF3\u8FC7\uFF0C\u5171\u4EAB\u4FDD\u6301\u5F00\u542F\u3002";

    private bool cardClipboardStarting;
    private CardNotificationTarget cardClipboardFeedbackTarget;
    private string cardClipboardFeedbackText;

    private void RefreshCardClipboard()
    {
        if (deviceCard == null) return;
        var target = GetAuthenticatedDeviceTarget(null);
        bool active = target != null && clipboardAutoSource != null && target == clipboardAutoTarget && ClipboardAutoCurrent();
        bool ready = !readOnlyDeviceRefresh && target != null;
        deviceCard.UpdateClipboard(ready && !cardClipboardStarting && !clipboardAutoStarting, active,
            ready && cardClipboardStarting, !active && ready && clipboardPreference.IsEnabled(target.DeviceId) ? "\u5DF2\u8BB0\u4F4F\u5F00\u542F\uFF0C\u7B49\u5F85\u624B\u673A\u63A5\u6536\u5C31\u7EEA\uFF1B\u70B9\u51FB\u53EF\u53D6\u6D88\u3002" : target != null && target == cardClipboardFeedbackTarget ? cardClipboardFeedbackText : null);
    }

    private readonly ClipboardAutoPreference clipboardPreference = new();
    private DispatcherTimer clipboardRestoreTimer;
    private long clipboardNextRestore;
    private CardNotificationTarget clipboardRestoreTarget;

    private void StartClipboardRestoreTimer()
    {
        clipboardRestoreTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
        clipboardRestoreTimer.Tick += async (_, _) =>
        {
            if (exiting || mqttShutdownPending || readOnlyDeviceRefresh || cardClipboardStarting || clipboardAutoStarting) return;
            var target = GetAuthenticatedDeviceTarget(null);
            if (target != clipboardRestoreTarget) { clipboardRestoreTarget = target; clipboardNextRestore = 0; }
            if (target == null || clipboardAutoSource != null || !clipboardPreference.IsEnabled(target.DeviceId) ||
                new WindowInteropHelper(this).Handle == IntPtr.Zero || Environment.TickCount64 < clipboardNextRestore) return;
            clipboardNextRestore = Environment.TickCount64 + 6000;
            await EnableCardClipboardAsync(target, restore: true);
        };
        clipboardRestoreTimer.Start();
    }

    private async void ClickCardClipboard()
    {
        if (cardClipboardStarting || clipboardAutoStarting || readOnlyDeviceRefresh) return;
        var target = GetAuthenticatedDeviceTarget(null);
        if (target == null) return;
        if (clipboardPreference.IsEnabled(target.DeviceId) ||
            (clipboardAutoSource != null && target == clipboardAutoTarget && ClipboardAutoCurrent()))
        {
            DisableRememberedClipboard(target, value => SetCardClipboardStatus(target, value));
            return;
        }
        await EnableCardClipboardAsync(target, restore: false);
    }

    private void SetCardClipboardStatus(CardNotificationTarget target, string value)
    {
        if (exiting || target != GetAuthenticatedDeviceTarget(null)) return;
        cardClipboardFeedbackTarget = target;
        cardClipboardFeedbackText = value;
        RefreshCardClipboard();
    }

    private void DisableRememberedClipboard(CardNotificationTarget target, Action<string> feedback)
    {
        StopClipboardAuto();
        if (target == null) return;
        mqttPublicBus?.PauseClipboard(target.DeviceId);
        SaveClipboardPreference(target, false, feedback);
        RefreshCardClipboard();
    }

    private void SaveClipboardPreference(CardNotificationTarget target, bool enabled, Action<string> feedback)
    {
        if (target == null || (enabled && (target != clipboardAutoTarget || !ClipboardAutoCurrent()))) return;
        try
        {
            clipboardPreference.SetEnabled(target.DeviceId, enabled);
            if (!enabled) feedback("\u526A\u8D34\u677F\u5171\u4EAB\u5DF2\u5173\u95ED\uFF0C\u4E0D\u518D\u81EA\u52A8\u6062\u590D\u3002");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            feedback("\u65E0\u6CD5\u4FDD\u5B58\u526A\u8D34\u677F\u8BBE\u7F6E\uFF1B\u672C\u6B21\u5207\u6362\u4ECD\u7136\u751F\u6548\u3002");
        }
    }

    private async Task EnableCardClipboardAsync(CardNotificationTarget target, bool restore)
    {
        var session = mqttPublicBus;
        if (session == null) return;
        if (clipboardAutoSource != null) StopClipboardAuto();
        long revision = clipboardAutoRevision;
        bool Current() => !exiting && !mqttShutdownPending && !readOnlyDeviceRefresh &&
            ReferenceEquals(session, mqttPublicBus) && target == GetAuthenticatedDeviceTarget(null) &&
            (!restore || clipboardPreference.IsEnabled(target.DeviceId));
        void Status(string value) { if (Current()) SetCardClipboardStatus(target, value); }

        cardClipboardStarting = true;
        try
        {
            if (!Current()) return;
            // A persisted preference is not a publish grant. Require fresh authenticated subscriptions first.
            if (restore && await session.ClipboardSubscriberConnectionAsync(target.DeviceId, passiveOnly: true) == null) return;
            if (!Current() || revision != clipboardAutoRevision) return;
            Status("\u6B63\u5728\u6838\u5BF9\u5F53\u524D\u624B\u673A\u7684\u63A5\u6536\u72B6\u6001\u3002");
            if (!session.ClipboardPublishingEpoch(target.DeviceId).HasValue)
                await session.EnableClipboardAsync(target.DeviceId, target.Transport, () => Current() && revision == clipboardAutoRevision,
                    () => deviceConnectionSelection.GetSelectedIfVersion(target.SelectionVersion) is { } selected &&
                        selected.Transport == target.Transport && selected.TransportId == target.Epoch);
            if (!Current() || revision != clipboardAutoRevision) return;
            if (await StartClipboardAutoAsync(Status, target, Current) && !restore)
                SaveClipboardPreference(target, true, Status);
        }
        catch (Exception)
        {
            if (target == GetAuthenticatedDeviceTarget(null) && ReferenceEquals(session, mqttPublicBus))
                session.PauseClipboard(target.DeviceId);
            Status("\u526A\u8D34\u677F\u672A\u5F00\u542F\uFF0C\u8BF7\u786E\u8BA4\u624B\u673A\u725B\u9A6C\u5171\u9E23\u603B\u7EBF\u5DF2\u5728\u7EBF\u3002");
        }
        finally { cardClipboardStarting = false; RefreshCardClipboard(); }
    }

    private bool ClipboardAutoCurrent()
    {
        var target = clipboardAutoTarget; var session = clipboardAutoSession;
        return target != null && session != null && !exiting && !mqttShutdownPending && !readOnlyDeviceRefresh && ReferenceEquals(session, mqttPublicBus) &&
            session.ClipboardPublishingEpoch(target.DeviceId).HasValue && deviceConnectionSelection.GetSelectedIfVersion(target.SelectionVersion) is { } selected &&
            selected.Transport == target.Transport && selected.TransportId == target.Epoch && ReferenceEquals(session.Connection, target.Connection);
    }

    private async Task<bool> StartClipboardAutoAsync(Action<string> feedback, CardNotificationTarget expected, Func<bool> canStart = null)
    {
        if (clipboardAutoStarting || clipboardAutoSource != null) return false;
        var target = GetAuthenticatedDeviceTarget(null); var session = mqttPublicBus; if (expected != null && target != expected) throw new InvalidOperationException("Clipboard target changed.");
        if (target == null || session == null || !session.ClipboardEnabledFor(target.DeviceId)) throw new InvalidOperationException("请先确认设备并启用剪贴板连接。");
        clipboardAutoStarting = true;
        long revision = ++clipboardAutoRevision;
        try
        {
            bool Current() => !exiting && !mqttShutdownPending && !readOnlyDeviceRefresh && revision == clipboardAutoRevision && (canStart?.Invoke() ?? true) && target == GetAuthenticatedDeviceTarget(null);
            await session.VerifyClipboardAsync(target.DeviceId, target.Transport, Current);
            var peer = await session.ClipboardSubscriberConnectionAsync(target.DeviceId);
            if (peer == null || !Current()) throw new InvalidOperationException("手机尚未同时订阅文本和图片。");
            var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle) ?? throw new InvalidOperationException("Windows 窗口不可用。");
            if (!AddClipboardFormatListener(source.Handle)) throw new InvalidOperationException("无法启用剪贴板通知。");
            clipboardAutoTarget = target; clipboardAutoSession = session; clipboardAutoPeer = peer.Value; clipboardAutoFeedback = feedback; clipboardAutoSource = source;
            try { clipboardAuto.Enable(GetClipboardSequenceNumber()); source.AddHook(ClipboardAutoHook); }
            catch { StopClipboardAuto(); throw; }
            clipboardAutoTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            clipboardAutoTimer.Tick += async (_, _) => { try { var current = ClipboardAutoCurrent() ? await session.ClipboardSubscriberConnectionAsync(target.DeviceId) : null; if (revision == clipboardAutoRevision && current != peer) StopClipboardAuto(); } catch { if (revision == clipboardAutoRevision) StopClipboardAuto(); } };
            clipboardAutoTimer.Start();
            feedback("自动发送已开启；未标记的程序写入也可能同步，手机结果待确认。");
        }
        finally { clipboardAutoStarting = false; }
        return true;
    }

    private void StopClipboardAuto()
    {
#if WEA_REVERSE_CLIPBOARD_PREVIEW
        stopReverseClipboardPreview?.Invoke();
#endif
        if (clipboardAutoSession != null && clipboardAutoTarget != null) clipboardAutoSession.PauseClipboard(clipboardAutoTarget.DeviceId);
        clipboardAutoRevision++; clipboardAuto.Disable(); clipboardAutoTimer?.Stop(); clipboardAutoTimer = null;
        if (clipboardAutoSource != null) { clipboardAutoSource.RemoveHook(ClipboardAutoHook); RemoveClipboardFormatListener(clipboardAutoSource.Handle); }
        clipboardAutoSource = null; clipboardAutoTarget = null; clipboardAutoSession = null; clipboardAutoPeer = Guid.Empty;
        clipboardAutoFeedback?.Invoke("自动发送已关闭；已提交的消息无法撤回。"); clipboardAutoFeedback = null; RefreshCardClipboard();
    }

    private IntPtr ClipboardAutoHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x031D) _ = ProcessClipboardAutoAsync(GetClipboardSequenceNumber());
        return IntPtr.Zero;
    }

    private async Task ProcessClipboardAutoAsync(uint sequence)
    {
        var session = clipboardAutoSession; var target = clipboardAutoTarget; var peer = clipboardAutoPeer; long revision = clipboardAutoRevision;
        if (session == null || target == null || !ClipboardAutoCurrent()) { StopClipboardAuto(); return; }
        try
        {
            if (await session.ClipboardSubscriberConnectionAsync(target.DeviceId) != peer || !ClipboardAutoCurrent() || revision != clipboardAutoRevision) { if (revision == clipboardAutoRevision) StopClipboardAuto(); return; }
            bool png = false;
            await clipboardAuto.ObserveAsync(sequence, ClipboardAutoCurrent, () =>
            {
                string owner = null;
                var hwnd = GetClipboardOwner();
                if (hwnd != IntPtr.Zero) { GetWindowThreadProcessId(hwnd, out var pid); if (pid == Environment.ProcessId) owner = "WEA"; else try { using var process = Process.GetProcessById((int)pid); owner = process.ProcessName; } catch { } }
                return ClipboardAutoMetadataPolicy.Inspect(Clipboard.ContainsData("ExcludeClipboardContentFromMonitorProcessing"), Clipboard.ContainsData("CanIncludeInClipboardHistory"), Clipboard.ContainsData("CanUploadToCloudClipboard"), owner);
            }, () =>
            {
                try { return ReadClipboardPayload(out png); }
                catch (ClipboardImageLimitException)
                {
                    if (revision == clipboardAutoRevision && ClipboardAutoCurrent() && GetClipboardSequenceNumber() == sequence)
                    {
                        clipboardAutoFeedback?.Invoke(ClipboardLimitHint);
                        long now = Environment.TickCount64;
                        if (lastClipboardLimitNotice == 0 || now - lastClipboardLimitNotice >= 5000)
                        {
                            lastClipboardLimitNotice = now;
                            try { trayIcon?.ShowBalloonTip(3000, "\u526A\u8D34\u677F", ClipboardLimitHint, System.Windows.Forms.ToolTipIcon.Info); } catch { }
                        }
                    }
                    throw; // ClipboardAutoGate skips this item; it preserves enablement.
                }
            }, GetClipboardSequenceNumber, async (bytes, token) =>
            {
                if (!ClipboardAutoCurrent() || await session.ClipboardSubscriberConnectionAsync(target.DeviceId) != peer || GetClipboardSequenceNumber() != sequence) return;
                bool matched = await session.SendClipboardAsync(target.DeviceId, target.Transport, png, bytes, () => ClipboardAutoCurrent() && revision == clipboardAutoRevision && GetClipboardSequenceNumber() == sequence, token,
                    async () => await session.ClipboardSubscriberConnectionAsync(target.DeviceId) == peer);
                ClipboardAutoPublishFeedback.Report(matched, revision == clipboardAutoRevision && ClipboardAutoCurrent(), StopClipboardAuto, clipboardAutoFeedback);
            });
        }
        catch (OperationCanceledException) { }
        catch { if (revision == clipboardAutoRevision) StopClipboardAuto(); }
    }

    private static byte[] ReadClipboardPayload(out bool png)
    {
        uint sequence = GetClipboardSequenceNumber();
        png = ClipboardImageEncoder.HasImage();
        if (png) return ClipboardImageEncoder.ReadCurrent(sequence);
        if (ScrcpyApplicationLauncher.DeclaresNativeTextClipboard(Path.Combine(AppContext.BaseDirectory, "scrcpy-test-manifest.json")))
            throw new InvalidOperationException("\u603B\u7EBF\u53EA\u4F20\u56FE\u7247\uFF0C\u6587\u5B57\u8BF7\u7528\u684C\u9762\u955C\u50CF\u3002");
        if (!Clipboard.ContainsText()) throw new InvalidOperationException();
        var text = Clipboard.GetText(); if (String.IsNullOrEmpty(text)) throw new InvalidOperationException();
        var payload = System.Text.Encoding.UTF8.GetBytes("WEA-CLIP-TEXT-1\n" + text);
        if (payload.Length > 65536) throw new InvalidOperationException();
        return payload;
    }
}
