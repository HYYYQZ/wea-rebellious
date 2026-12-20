#if WEA_REVERSE_CLIPBOARD_PREVIEW
using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Wea.Core;
using Wea.Fluent;

namespace Wea.App;

public partial class MainWindow
{
    private Action stopReverseClipboardPreview;

    private void AddReverseClipboardPreview()
    {
        var panel = new StackPanel();
        panel.Children.Add(Text("手机 → 此电脑剪贴板（预览）", 19, fg));
        var status = Text("一次只接收当前已配对手机发来的一段文字。", 13, muted);
        panel.Children.Add(status);
        var prepare = Btn("准备接收一次");
        panel.Children.Add(prepare);
        var cancel = Btn("取消接收");
        cancel.IsEnabled = false;
        panel.Children.Add(cancel);
        var expiry = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
        CancellationTokenSource pending = null;
        IDisposable lease = null;

        void Finish(string message)
        {
            if (pending == null) return;
            var old = pending;
            pending = null;
            old.Cancel();
            expiry.Stop();
            lease?.Dispose();
            lease = null;
            if (stopReverseClipboardPreview == Stop) stopReverseClipboardPreview = null;
            status.Text = message;
            prepare.IsEnabled = true;
            cancel.IsEnabled = false;
            old.Dispose();
        }

        void Stop() => Finish("本次接收已取消。");
        expiry.Tick += (_, _) => Finish("45 \u79d2\u5185\u672a\u6536\u5230\u53ef\u5199\u5165\u7684\u6587\u5b57\u3002\u8bf7\u770b\u624b\u673a\u56de\u4f20\u533a\u662f\u5426\u663e\u793a\u7535\u8111\u5df2\u5c31\u7eea\uff0c\u518d\u51c6\u5907\u4e00\u6b21\u3002");
        panel.Unloaded += (_, _) => Stop();
        cancel.Click += (_, _) => Stop();
        prepare.Click += async (_, _) =>
        {
            var target = GetAuthenticatedDeviceTarget(null);
            var session = clipboardAutoSession;
            var broker = session?.Broker;
            var connection = session?.Connection;
            var peer = clipboardAutoPeer;
            var revision = clipboardAutoRevision;
            var sendEpoch = target == null ? null : session?.ClipboardPublishingEpoch(target.DeviceId);
            if (target == null || broker == null || connection == null || peer == Guid.Empty ||
                target != clipboardAutoTarget || !sendEpoch.HasValue || !ClipboardAutoCurrent())
            {
                status.Text = "请先开启此设备的剪贴板共享，并确认手机已就绪。";
                return;
            }

            stopReverseClipboardPreview?.Invoke();
            var attempt = new CancellationTokenSource();
            var token = attempt.Token;
            var deadline = Environment.TickCount64 + 45000;
            pending = attempt;
            stopReverseClipboardPreview = Stop;
            prepare.IsEnabled = false;
            cancel.IsEnabled = true;
            status.Text = "正在核对手机会话…";
            expiry.Start();

            bool Current() => ReferenceEquals(pending, attempt) && !token.IsCancellationRequested &&
                Environment.TickCount64 < deadline && ClipboardAutoCurrent() &&
                ReferenceEquals(session, clipboardAutoSession) && ReferenceEquals(broker, session.Broker) &&
                ReferenceEquals(connection, session.Connection) && revision == clipboardAutoRevision &&
                target == clipboardAutoTarget && peer == clipboardAutoPeer &&
                session.ClipboardPublishingEpoch(target.DeviceId) == sendEpoch &&
                target == GetAuthenticatedDeviceTarget(null);

            try
            {
                var offer = await broker.OfferReverseTextAsync(connection, target.DeviceId, async (id, text) =>
                {
                    if (token.IsCancellationRequested || Dispatcher.HasShutdownStarted) return false;
                    // A successful MQTT receipt requires the Windows clipboard write,
                    // not merely queueing a Dispatcher callback. No retry or late write.
                    long writeDeadline = Environment.TickCount64 + 2500;
                    bool CanWrite() => Environment.TickCount64 < writeDeadline && Current();
                    var operation = Dispatcher.InvokeAsync(async () =>
                    {
                        if (!ReferenceEquals(pending, attempt)) return false;
                        try
                        {
                            if (!CanWrite() || await session.ClipboardSubscriberConnectionAsync(target.DeviceId)
                                    .WaitAsync(TimeSpan.FromMilliseconds(900), token) != peer || !CanWrite())
                            {
                                if (ReferenceEquals(pending, attempt)) Finish("\u4f1a\u8bdd\u5df2\u53d8\u66f4\u6216\u5199\u5165\u8d85\u65f6\uff0c\u672a\u5199\u5165\u3002");
                                return false;
                            }
                            bool written = ReverseClipboardWindowsWrite.Apply(id, text);
                            Finish(written ? "\u5df2\u5199\u5165 Windows \u526a\u8d34\u677f\u3002" :
                                "Windows \u526a\u8d34\u677f\u6682\u65f6\u65e0\u6cd5\u5199\u5165\uff0c\u672a\u91cd\u8bd5\u3002");
                            return written;
                        }
                        catch (Exception)
                        {
                            if (ReferenceEquals(pending, attempt)) Finish("\u672a\u5b8c\u6210\u63a5\u6536\uff0c\u672a\u91cd\u8bd5\u3002");
                            return false;
                        }
                    }, DispatcherPriority.Normal);
                    try { return await operation.Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
                    catch (TimeoutException) { operation.Abort(); return false; }
                    catch (OperationCanceledException) { return false; }
                }, token, expectedPeer: peer);
                if (!Current())
                {
                    offer.Dispose();
                    if (ReferenceEquals(pending, attempt)) Finish("设备连接已变更，未开启接收。");
                    return;
                }
                lease = offer;
                status.Text = "\u5df2\u51c6\u5907\u63a5\u6536\u4e00\u6b21\u3002\u8bf7\u5728 45 \u79d2\u5185\u6253\u5f00\u624b\u673a\u725b\u9a6c\uff0c\u7b49\u51fa\u73b0\u300c\u7535\u8111\u5df2\u51c6\u5907\u300d\uff0c\u518d\u70b9\u53d1\u9001\u3002";
            }
            catch (Exception)
            {
                if (ReferenceEquals(pending, attempt)) Finish("手机回传尚未就绪，请确认使用双端预览版本。");
            }
        };
        content.Children.Add(Card(panel));
    }
}
#endif
