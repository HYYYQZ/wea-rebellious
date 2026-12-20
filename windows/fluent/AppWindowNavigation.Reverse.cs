#if WEA_LOCAL_DRAFT_PREVIEW && WEA_REVERSE_CLIPBOARD_PREVIEW
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Threading;
using Wea.App;
using Wea.Core;

namespace Wea.Fluent;

internal sealed partial class AppWindowNavigation
{
    static AppWindowNavigation activeReverseWindow;
    Guid reverseDevice;
    Func<bool> reverseSelected;
    Button reverseButton;
    ReverseSession reverseSession;
    long reverseGeneration;
    bool reverseChanging;
    bool reverseRetired;

    sealed class ReverseSession
    {
        internal readonly AppWindowDraftPipe Endpoint = new(true);
        internal readonly CancellationTokenSource Cancel = new();
        internal int Enabled = 1;
        internal void Revoke()
        {
            if (Interlocked.Exchange(ref Enabled, 0) == 0) return;
            Cancel.Cancel();
            Endpoint.Dispose();
        }
    }

    bool HasReverse => reverseDevice != Guid.Empty && !reverseRetired;
    bool ReverseTargetCurrent() => HasReverse && CanSend() && reverseSelected?.Invoke() == true;
    static bool SameReverseOwner(AppWindowNavigation window) => ReferenceEquals(Volatile.Read(ref activeReverseWindow), window);

    Button ConfigureReverseButton(Button b)
    {
        reverseButton = b;
        b.Click += async (_, _) => await ToggleReverseAsync();
        return b;
    }

    void ShowReverse(string detail = null)
    {
        var b = reverseButton;
        if (b == null || !b.Dispatcher.CheckAccess() || b.Dispatcher.HasShutdownStarted) return;
        bool on = reverseSession != null;
        b.IsEnabled = !reverseChanging && HasReverse;
        b.Opacity = on ? 1.0 : 0.72;
        string title = on ? "关闭手机文字回传" : "接收手机文字";
        System.Windows.Automation.AutomationProperties.SetName(b, title);
        b.ToolTip = detail ?? (on ? "本会话已允许接收。点击关闭。" : "仅接收此已配对镜像的新文字，退出即停。");
    }

    async Task ToggleReverseAsync()
    {
        if (reverseChanging) return;
        if (reverseSession != null)
        {
            await StopReverseAsync();
            return;
        }

        if (!ReverseTargetCurrent()) { ShowReverse("当前镜像或配对已变更。"); return; }
        if (Interlocked.CompareExchange(ref activeReverseWindow, this, null) != null)
        {
            ShowReverse("请先关闭另一个镜像窗口的文字回传。");
            return;
        }

        reverseChanging = true;
        ShowReverse("正在连接当前镜像……");
        ReverseSession lease = null;
        bool enabled = false;
        try
        {
            bool Live() => SameReverseOwner(this) && ReverseTargetCurrent() &&
                (lease == null || Volatile.Read(ref lease.Enabled) == 1);
            if (!await Task.Run(authorized) || !Live()) return;
            draftChannel ??= await draftPipe.ConnectAsync(child, Live, CancellationToken.None);
            if (draftChannel == null || !Live() || reverseGeneration == long.MaxValue) return;
            lease = new ReverseSession();
            reverseSession = lease;
            var dt = reverseButton.Dispatcher;
            var activation = new ScrcpyReverseActivation(new ReverseScope(reverseDevice, Guid.NewGuid()), Guid.NewGuid());
            var sink = new ScrcpyReverseWindowsReceiver(dt, activation, () =>
                new ScrcpyReverseState(activation, Live(), Live()));
            var receive = ScrcpyReversePipe.ReceiveOwnedAsync(lease.Endpoint, child,
                () => Volatile.Read(ref lease.Enabled) == 1 && SameReverseOwner(this),
                async (sequence, text) =>
                {
                    if (!await Task.Run(authorized).ConfigureAwait(false) || dt.HasShutdownStarted ||
                        Volatile.Read(ref lease.Enabled) == 0) return;
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lease.Cancel.Token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(2));
                    await dt.InvokeAsync(() =>
                    {
                        if (deadline.IsCancellationRequested || !Live()) return;
                        var now = DateTimeOffset.UtcNow;
                        sink.Receive(new ScrcpyReverseObservation(activation,
                            new ReverseText(activation.Scope, Guid.NewGuid(), sequence, now.AddSeconds(2), text),
                            ReverseOrigin.ObservedNewClipboardChange, false, true), now);
                    }, DispatcherPriority.Normal, deadline.Token).Task.ConfigureAwait(false);
                }, lease.Cancel.Token);
            _ = ObserveReverseEndAsync(receive, lease);
            enabled = await draftChannel.ConfigureReverseAsync(++reverseGeneration, lease.Endpoint.Name,
                Live, lease.Cancel.Token) == AppWindowDraftChannel.Result.Queued && Live();
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { /* Scope remains revoked on any uncertain setup. */ }
        finally
        {
            reverseChanging = false;
            if (!enabled)
            {
                await StopReverseAsync();
                ShowReverse("未确认接收通道，已关闭。");
            }
            else ShowReverse();
        }
    }

    async Task ObserveReverseEndAsync(Task receive, ReverseSession lease)
    {
        try { await receive; }
        catch (Exception e) when (e is IOException or OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { }
        if (!ReferenceEquals(reverseSession, lease)) return;
        lease.Revoke();
        if (reverseChanging) return;
        await StopReverseAsync();
    }

    async Task StopReverseAsync()
    {
        var lease = Interlocked.Exchange(ref reverseSession, null);
        lease?.Revoke(); // Revoke the local writer and close its pipe before asking the phone.
        if (!SameReverseOwner(this)) return;
        reverseChanging = true;
        ShowReverse("正在关闭……");
        try
        {
            if (lease != null && draftChannel != null &&
                await draftChannel.ConfigureReverseAsync(0, null, () => Volatile.Read(ref disposed) == 0,
                    CancellationToken.None) != AppWindowDraftChannel.Result.Queued)
            {
                reverseRetired = true;
                draftPipe?.Dispose(); // Native control-pipe loss also revokes the remote listener.
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException)
        {
            reverseRetired = true;
            draftPipe?.Dispose();
        }
        finally
        {
            Interlocked.CompareExchange(ref activeReverseWindow, null, this);
            reverseChanging = false;
            ShowReverse();
        }
    }

    void ReverseWindowDisposed()
    {
        Interlocked.Exchange(ref reverseSession, null)?.Revoke();
        Interlocked.CompareExchange(ref activeReverseWindow, null, this);
    }
}
#endif
