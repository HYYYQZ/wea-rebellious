using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Windows.Data.Xml.Dom;
using Windows.Foundation;
using Windows.UI.Notifications;
using Wea.Notification;

namespace Wea.App;

internal sealed record ToastActivationRequest(Guid EventId, Guid DeviceId, string Package, long TokenDeadline, DateTimeOffset MessageExpiresAtUtc);

/// <summary>Submits an already-authenticated, expiring event to the current user's Windows Toast API.</summary>
internal sealed class WindowsToastNotificationSink : INotificationSink, IExpiringNotificationSink, IDisposable
{
#if WEA_Z2R_TEST
    private const string Group = "wea-z2r-test-mqtt-bridge";
#else
    private const string Group = "wea-synthetic-mqtt-bridge";
#endif
    private static readonly TimeSpan ActivationLifetime = TimeSpan.FromMinutes(2);
    private const int MaximumPendingActivations = 128;
    private readonly Dispatcher dispatcher;
    private readonly Guid expectedDevice;
    private readonly AppAppearanceStore appearanceStore;
    private readonly Action<ToastActivationRequest> activation;
    private readonly ConcurrentDictionary<string, PendingActivation> pending = new(StringComparer.Ordinal);
    private readonly int sessionId;
    private string presentationDiagnostic = "尚未提交 Toast。";
    private int disposed;
#if WEA_Z2R_TEST
    private readonly Action<string> localStage;
    private readonly Action<int> localFailed;
    internal string LocalSafeDiagnostic { get; private set; } = "尚未取得系统状态";
    private void TraceLocalStage(string value) => localStage?.Invoke(value);
#endif

    internal event Action<string> PresentationDiagnosticChanged;
    internal event Action<Guid, string, DateTimeOffset, bool> ActivationDiagnosticChanged;
    internal string PresentationDiagnostic => Volatile.Read(ref presentationDiagnostic);

    private sealed record PendingActivation(Guid EventId, Guid DeviceId, string Package, long TokenDeadline, DateTimeOffset MessageExpiresAtUtc, ToastNotification Toast,
        TypedEventHandler<ToastNotification, object> ActivatedHandler, TypedEventHandler<ToastNotification, ToastFailedEventArgs> FailedHandler)
    {
        internal void Release() { Toast.Activated -= ActivatedHandler; Toast.Failed -= FailedHandler; }
    }
    private readonly DispatcherTimer expiryTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    private void TraceActivation(Guid eventId, string stage, DateTimeOffset? time = null, bool begin = false)
    {
        try { ActivationDiagnosticChanged?.Invoke(eventId, stage, time ?? DateTimeOffset.UtcNow, begin); } catch (Exception) { }
    }

    private bool RemovePending(string token, out PendingActivation item)
    {
        if (!pending.TryRemove(token, out item)) return false;
        item.Release();
        return true;
    }

    private void PruneExpired()
    {
        long now = Stopwatch.GetTimestamp();
        foreach (var item in pending)
            if (item.Value.TokenDeadline <= now || item.Value.MessageExpiresAtUtc <= DateTimeOffset.UtcNow)
                RemovePending(item.Key, out _);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    public WindowsToastNotificationSink(Guid expectedDevice, Action<ToastActivationRequest> activation
#if WEA_Z2R_TEST
        , Action<string> localStage = null, Action<int> localFailed = null
#endif
        , AppAppearanceStore appearanceStore = null)
    {
        this.appearanceStore = appearanceStore;
#if WEA_Z2R_TEST
        this.localStage = localStage;
        this.localFailed = localFailed;
        TraceLocalStage("constructor.identity");
#endif
        if (expectedDevice == Guid.Empty) throw new ArgumentException("A confirmed logical device identity is required.", nameof(expectedDevice));
#if WEA_Z2R_TEST
        TraceLocalStage("constructor.interactive-session");
#endif
        if (!Environment.UserInteractive || Application.Current?.Dispatcher is null) throw new InvalidOperationException("An interactive Windows user session is required for Toast delivery.");
#if WEA_Z2R_TEST
        TraceLocalStage("constructor.shortcut-registration");
#endif
        if (!WindowsToastAppRegistration.IsCurrentUserRegistered()) throw new InvalidOperationException("The current WEA.exe Toast shortcut is not registered for this Windows user.");
        this.expectedDevice = expectedDevice;
        this.activation = activation ?? throw new ArgumentNullException(nameof(activation));
        dispatcher = Application.Current.Dispatcher;
#if WEA_Z2R_TEST
        TraceLocalStage("constructor.session-id");
#endif
        sessionId = Process.GetCurrentProcess().SessionId;
#if WEA_Z2R_TEST
        TraceLocalStage("constructor.set-app-id");
#endif
        Marshal.ThrowExceptionForHR(SetCurrentProcessExplicitAppUserModelID(WindowsToastAppRegistration.AppUserModelId));
        expiryTimer.Tick += (_, _) => PruneExpired();
        expiryTimer.Start();
    }

    public async Task<bool> DeliverAsync(NotificationEvent value, CancellationToken cancellationToken)
        => await DeliverAsync(value, DateTimeOffset.UtcNow.Add(ActivationLifetime), cancellationToken);

    public async Task<bool> DeliverAsync(NotificationEvent value, DateTimeOffset messageExpiresAtUtc, CancellationToken cancellationToken)
    {
#if WEA_Z2R_TEST
        TraceLocalStage("delivery.validate-and-dispatch");
#endif
        if (value is null || messageExpiresAtUtc <= DateTimeOffset.UtcNow || Volatile.Read(ref disposed) != 0 || cancellationToken.IsCancellationRequested) return false;
        return await dispatcher.InvokeAsync(() => Show(value, messageExpiresAtUtc, cancellationToken), DispatcherPriority.Normal, cancellationToken);
    }

    private bool Show(NotificationEvent value, DateTimeOffset messageExpiresAtUtc, CancellationToken cancellationToken)
    {
#if WEA_Z2R_TEST
        TraceLocalStage("show.validate");
#endif
        cancellationToken.ThrowIfCancellationRequested();
        if (messageExpiresAtUtc <= DateTimeOffset.UtcNow || Volatile.Read(ref disposed) != 0 || Process.GetCurrentProcess().SessionId != sessionId) return false;
        long now = Stopwatch.GetTimestamp();
        PruneExpired();
        if (pending.Count >= MaximumPendingActivations) return false;
#if WEA_Z2R_TEST
        TraceLocalStage("show.create-activation-token");
#endif
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        long tokenDeadline = now + (long)(ActivationLifetime.TotalSeconds * Stopwatch.Frequency);
        DateTimeOffset tokenExpiresAtUtc = DateTimeOffset.UtcNow.Add(ActivationLifetime);
        DateTimeOffset toastExpiresAtUtc = messageExpiresAtUtc < tokenExpiresAtUtc ? messageExpiresAtUtc : tokenExpiresAtUtc;
        Guid eventId = value.EventId;
        TraceActivation(eventId, "准备 Show", begin: true);

        try
        {
#if WEA_Z2R_TEST
            TraceLocalStage("show.create-markup");
#endif
            string markup = ToastMarkup.Create(value, ToastAppLogo.Resolve(appearanceStore, expectedDevice, value.Package)).Replace("<toast>", "<toast launch=\"" + token + "\">", StringComparison.Ordinal);
#if WEA_Z2R_TEST
            TraceLocalStage("show.xml-document");
#endif
            var xml = new XmlDocument();
#if WEA_Z2R_TEST
            TraceLocalStage("show.xml-load");
#endif
            xml.LoadXml(markup);
            string tag = eventId.ToString("N");
#if WEA_Z2R_TEST
            TraceLocalStage("show.toast-and-properties");
#endif
            var toast = new ToastNotification(xml)
            {
                Tag = tag,
                Group = Group,
                ExpirationTime = toastExpiresAtUtc
            };
#if WEA_Z2R_TEST
            TraceLocalStage("show.activation-handler");
#endif
            TypedEventHandler<ToastNotification, object> activatedHandler = (_, args) =>
            {
                DateTimeOffset clickedUtc = DateTimeOffset.UtcNow;
                long clickedTicks = Stopwatch.GetTimestamp();
                TraceActivation(eventId, "Activated 已到达；截止=" + toastExpiresAtUtc.ToLocalTime().ToString("HH:mm:ss.fff"), clickedUtc);
                dispatcher.BeginInvoke(new Action(() => OnActivated(eventId, token, args, clickedUtc, clickedTicks, tokenDeadline, messageExpiresAtUtc)));
            };
#if WEA_Z2R_TEST
            TraceLocalStage("show.create-notifier");
#endif
            var notifier = ToastNotificationManager.CreateToastNotifier(WindowsToastAppRegistration.AppUserModelId);
#if WEA_Z2R_TEST
            TraceLocalStage("show.notifier-setting");
#endif
            string setting = "unavailable";
            string settingError = "none";
            string failedErrorCode = "none";
#if WEA_Z2R_TEST
            TraceLocalStage("show.failed-handler");
#endif
            TypedEventHandler<ToastNotification, ToastFailedEventArgs> failedHandler = (sender, args) =>
            {
                RemovePending(token, out _);
                string errorCode;
                try { errorCode = "0x" + unchecked((uint)args.ErrorCode.HResult).ToString("X8"); }
                catch (Exception) { errorCode = "unavailable"; }
#if WEA_Z2R_TEST
                try { localFailed?.Invoke(args.ErrorCode.HResult); } catch (Exception) { }
#endif
                failedErrorCode = errorCode;
                UpdatePresentationDiagnostic(BuildDiagnostic(setting, tag, toastExpiresAtUtc, null, errorCode));
            };
            toast.Activated += activatedHandler;
            toast.Failed += failedHandler;
            pending[token] = new PendingActivation(eventId, expectedDevice, value.Package, tokenDeadline, messageExpiresAtUtc, toast, activatedHandler, failedHandler);
            cancellationToken.ThrowIfCancellationRequested();
#if WEA_Z2R_TEST
            TraceLocalStage("show.notifier-show");
#endif
            ToastSettingDiagnostic.ReadThenShow(() => notifier.Setting.ToString(), readSetting => { setting = readSetting; notifier.Show(toast); }, out settingError);
            TraceActivation(eventId, "Show 已返回");
            int historyMatches = 0;
            DateTimeOffset? historyExpiry = null;
            string historyError = null;
            try
            {
#if WEA_Z2R_TEST
                TraceLocalStage("show.history");
#endif
                var matches = ToastNotificationManager.History.GetHistory(WindowsToastAppRegistration.AppUserModelId)
                    .Where(item => StringComparer.Ordinal.Equals(item.Tag, tag) && StringComparer.Ordinal.Equals(item.Group, Group))
                    .ToArray();
                historyMatches = matches.Length;
                historyExpiry = matches.FirstOrDefault()?.ExpirationTime;
            }
            catch (Exception error) { historyError = "0x" + unchecked((uint)Marshal.GetHRForException(error)).ToString("X8"); }
#if WEA_Z2R_TEST
            TraceLocalStage("show.presentation-diagnostic");
            if (localStage is not null)
                LocalSafeDiagnostic = "ToastNotifier.Setting=" + setting + "; Setting.HResult=" + settingError +
                    "; Show=returned; Failed.ErrorCode=" + failedErrorCode +
                    "; History=" + (historyError is null ? historyMatches.ToString() : historyError);
#endif
            UpdatePresentationDiagnostic(BuildDiagnostic(setting + "; Setting.HResult=" + settingError, tag, toastExpiresAtUtc, historyExpiry, failedErrorCode, historyMatches, historyError));
            return true;
        }
        catch
        {
            RemovePending(token, out _);
            throw;
        }
    }

    private static string BuildDiagnostic(string setting, string tag, DateTimeOffset submittedExpiry, DateTimeOffset? historyExpiry, string failedErrorCode, int historyMatches = 0, string historyError = null)
    {
        DateTimeOffset? actualExpiry = historyExpiry;
        double remainingSeconds = Math.Max(0, ((actualExpiry ?? submittedExpiry) - DateTimeOffset.UtcNow).TotalSeconds);
        string history = historyError is null ? historyMatches.ToString() : "unavailable:" + historyError;
        string expirySource = actualExpiry.HasValue ? "history" : "submitted";
        return $"ToastNotifier.Setting={setting}; Failed.ErrorCode={failedErrorCode}; Tag={tag}; Group={Group}; HistoryEntries={history}; ExpirySource={expirySource}; ExpiryRemainingSeconds={remainingSeconds:F1}";
    }

    private void UpdatePresentationDiagnostic(string value)
    {
        Volatile.Write(ref presentationDiagnostic, value);
        try { PresentationDiagnosticChanged?.Invoke(value); } catch (Exception) { }
    }

    private void OnActivated(Guid eventId, string token, object args, DateTimeOffset clickedUtc, long clickedTicks, long tokenDeadline, DateTimeOffset messageDeadline)
    {
        TraceActivation(eventId, "已进入 Dispatcher；正在校验");
        if (Volatile.Read(ref disposed) != 0 || Process.GetCurrentProcess().SessionId != sessionId)
        { TraceActivation(eventId, "拒绝：宿主已停止或会话变化"); return; }
        if (args is not ToastActivatedEventArgs activated || !StringComparer.Ordinal.Equals(activated.Arguments, token))
        { TraceActivation(eventId, "拒绝：激活参数不匹配"); return; }
        if (!RemovePending(token, out var item))
        { TraceActivation(eventId, "拒绝：" + ToastActivationTimeline.ClassifyMissing(false, clickedTicks, tokenDeadline, clickedUtc, messageDeadline)); return; }
        if (Stopwatch.GetTimestamp() > item.TokenDeadline || item.MessageExpiresAtUtc <= DateTimeOffset.UtcNow)
        { TraceActivation(eventId, "拒绝：令牌或消息已过期"); return; }
        if (item.DeviceId != expectedDevice)
        { TraceActivation(eventId, "拒绝：设备身份不匹配"); return; }
        TraceActivation(eventId, "一次性校验通过；进入业务处理");
        activation(new ToastActivationRequest(item.EventId, item.DeviceId, item.Package, item.TokenDeadline, item.MessageExpiresAtUtc));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        expiryTimer.Stop();
        foreach (var item in pending) RemovePending(item.Key, out _);
        PresentationDiagnosticChanged = null;
        ActivationDiagnosticChanged = null;
        try { ToastNotificationManager.History.RemoveGroup(Group, WindowsToastAppRegistration.AppUserModelId); }
        catch (Exception) { }
    }
}
