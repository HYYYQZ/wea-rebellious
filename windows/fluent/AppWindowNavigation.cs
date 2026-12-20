using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Wea.Core;

namespace Wea.Fluent;

// The virtual display is learned only from our launched scrcpy process.
// The nonzero display ID and original ADB epoch are never inferred or retried.
internal sealed partial class AppWindowNavigation : IDisposable
{
    static readonly Regex DisplayLine = new(@"\A\[server\] INFO: New display: [0-9]{1,5}x[0-9]{1,5}/[0-9]{1,5} \(id=([1-9][0-9]{0,9})\)\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    readonly string transport;
    readonly ulong epoch;
    readonly Func<bool> authorized;
    readonly bool primaryMirror;
    readonly string appPackage;
    readonly Func<Process, Task<bool>> reopenWindow;
    readonly TcpClient tracker = new(AddressFamily.InterNetwork);
    readonly TaskCompletionSource<bool> trackingReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int tracking, disposed, displayId;
    Process child;
    DispatcherTimer timer;
    HwndSource toolbar;
    IntPtr owner;
    int pending, tries, ownerUpdateQueued;
    WinEventProc ownerEvent;
    IntPtr locationHook, visibilityHook, stateHook;
    string ownerTitle;
    AppWindowPlacement placement;
    AppWindowPlacement.Entry remembered;
    System.Drawing.Rectangle? observedPlacement, pendingPlacement;
    long placementChangedAt;
    bool movingOwner;

    internal enum NavigationKey { Menu, Home, Back, ReopenApp, Recents, DraftClear }

    AppWindowNavigation(string transport, ulong epoch, Func<bool> authorized, bool primaryMirror, string appPackage,
        Func<Process, Task<bool>> reopenWindow)
    {
        this.transport = transport;
        this.epoch = epoch;
        this.authorized = authorized;
        this.primaryMirror = primaryMirror;
        this.appPackage = primaryMirror || !ValidPackage(appPackage) ? null : appPackage;
        this.reopenWindow = this.appPackage == null ? null : reopenWindow;
    }

    internal static AppWindowNavigation Prepare(string transport, string epoch, Func<bool> authorized, string package = null,
        Func<Process, Task<bool>> reopenWindow = null) =>
        Prepare(transport, epoch, authorized, primaryMirror: false, package, reopenWindow);

    // Mirror is explicit at the controlled full-display launch entry point.
    // A missing or malformed app-window log must never grant access to display 0.
    internal static AppWindowNavigation PrepareMirror(string transport, string epoch, Func<bool> authorized) =>
        Prepare(transport, epoch, authorized, primaryMirror: true, appPackage: null, reopenWindow: null);

    static AppWindowNavigation Prepare(string transport, string epoch, Func<bool> authorized, bool primaryMirror, string appPackage,
        Func<Process, Task<bool>> reopenWindow)
    {
        if (authorized == null || String.IsNullOrEmpty(transport) ||
            !UInt64.TryParse(epoch, NumberStyles.None, CultureInfo.InvariantCulture, out ulong transportId) || transportId == 0)
            return null;
        var navigation = new AppWindowNavigation(transport, transportId, authorized, primaryMirror, appPackage, reopenWindow);
        _ = Task.Run(navigation.TrackOriginalConnection);
        if (navigation.trackingReady.Task.Wait(1000) && navigation.trackingReady.Task.Result) return navigation;
        navigation.Dispose();
        return null;
    }

    async Task TrackOriginalConnection()
    {
        try
        {
            await tracker.ConnectAsync(IPAddress.Loopback, 5037).ConfigureAwait(false);
            using var stream = tracker.GetStream();
            SendRequest(stream, "host:track-devices-l");
            ExpectOkay(stream);
            var frame = new byte[4];
            while (Volatile.Read(ref disposed) == 0)
            {
                await stream.ReadExactlyAsync(frame).ConfigureAwait(false);
                if (!Int32.TryParse(Encoding.ASCII.GetString(frame), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int len))
                    break;
                var payload = new byte[len];
                await stream.ReadExactlyAsync(payload).ConfigureAwait(false);
                // Once the original connection disappears, never restore navigation on this window.
                if (DeviceList.Parse(Encoding.UTF8.GetString(payload)).Count(d =>
                    d.Transport == transport && d.State == "device" &&
                    d.TransportId == epoch.ToString(CultureInfo.InvariantCulture)) != 1) break;
                Volatile.Write(ref tracking, 1);
                trackingReady.TrySetResult(true);
            }
        }
        catch (Exception error) when (error is IOException or SocketException or InvalidOperationException or ObjectDisposedException or ArgumentException)
        { /* A missing or restarted ADB server never causes a fallback. */ }
        finally
        {
            Volatile.Write(ref tracking, 0);
            trackingReady.TrySetResult(false);
            tracker.Dispose();
        }
    }

    internal void ObserveScrcpyOutput(string line)
    {
        if (primaryMirror || line == null || line.Length > 96 || Volatile.Read(ref disposed) != 0) return;
        var match = DisplayLine.Match(line);
        if (!match.Success || !Int32.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int found))
            return;
        int prior = Interlocked.CompareExchange(ref displayId, found, 0);
        if (prior != 0 && prior != found) Interlocked.Exchange(ref displayId, -1);
    }

    internal static AppWindowNavigation PreparePlacementOnly() =>
        new(null, 0, null, primaryMirror: false, appPackage: null, reopenWindow: null);

    internal void Attach(Process process, string title, AppWindowPlacement appPlacement = null)
    {
        child = process;
        ownerTitle = title;
        placement = appPlacement;
        remembered = placement?.Load();
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted) { Dispose(); return; }
        dispatcher.BeginInvoke(new Action(() =>
        {
            if (dispatcher.HasShutdownStarted) { Dispose(); return; }
            timer = new DispatcherTimer(DispatcherPriority.Background)
            { Interval = TimeSpan.FromMilliseconds(160) };
            timer.Tick += (_, _) => UpdateToolbar();
            dispatcher.ShutdownStarted += OnDispatcherShutdown;
            timer.Start();
        }));
    }

    void OnDispatcherShutdown(object sender, EventArgs args) => CloseToolbar();

#if WEA_LOCAL_DRAFT_PREVIEW
    AppWindowDraftPipe draftPipe;
    AppWindowPlacement draftPlacement;
    AppWindowPlacement.Entry savedDraftPosition;
AppWindowDraftChannel draftChannel;
bool draftEnterSupported;
internal string PrepareLocalDraft(Guid pairedDevice, string manifest, Func<bool> currentMirrorSelection = null)
{
    if (pairedDevice == Guid.Empty || authorized == null || !Wea.Core.ScrcpyApplicationLauncher.DeclaresLocalDraft(manifest)) return null;
    draftPlacement = AppWindowPlacement.CreateDraft(pairedDevice, appPackage, primaryMirror);
    draftPipe = new AppWindowDraftPipe();
    draftEnterSupported = Wea.Core.ScrcpyApplicationLauncher.DeclaresDraftEnter(manifest);
#if WEA_REVERSE_CLIPBOARD_PREVIEW
    if (primaryMirror && currentMirrorSelection != null && ScrcpyApplicationLauncher.DeclaresDraftReverse(manifest))
    {
        reverseDevice = pairedDevice;
        reverseSelected = currentMirrorSelection;
    }
#endif
    return draftPipe.Name;
}

async Task<(string Notice, bool Queued)> SubmitLocalDraftAsync(string text, Func<bool> stillActive)
{
    bool Current() => stillActive() && localDraft?.IsActive == true && HasLocalDraft && CanSend();
    if (draftPipe == null)
        return ("\u76ee\u6807\u7a97\u53e3\u542f\u52a8\u65f6\u6ca1\u6709\u5f00\u542f\u672c\u5730\u8f93\u5165\u6846\u3002\u8bf7\u5173\u95ed\u76ee\u6807\u7a97\u53e3\u540e\u91cd\u5f00\uff1b\u8bf7\u5148\u7559\u5b58\u8349\u7a3f\u3002", false);
    if (localDraft?.IsActive != true || !HasLocalDraft)
        return ("\u8349\u7a3f\u672a\u805a\u7126\uff1b\u8bf7\u5148\u7559\u5b58\u8349\u7a3f\u3002", false);
    if (!CanSend())
        return ("\u539f ADB \u8fde\u63a5\u6216\u7a97\u53e3\u5df2\u5931\u6548\u3002\u8bf7\u6062\u590d\u8bbe\u5907\u8fde\u63a5\u540e\u91cd\u5f00\u76ee\u6807\u7a97\u53e3\uff1b\u8bf7\u5148\u7559\u5b58\u8349\u7a3f\u3002", false);
    if (!await Task.Run(authorized))
        return ("\u8bbe\u5907\u4f1a\u8bdd\u5df2\u53d8\u5316\u6216\u672a\u8fde\u63a5\u3002\u8bf7\u7b49\u8bbe\u5907\u5361\u5c31\u7eea\u540e\u91cd\u5f00\u76ee\u6807\u7a97\u53e3\uff1b\u8bf7\u5148\u7559\u5b58\u8349\u7a3f\u3002", false);
    if (!Current())
        return ("\u76ee\u6807\u7a97\u53e3\u5df2\u53d8\u5316\uff1b\u8bf7\u5148\u7559\u5b58\u8349\u7a3f\u3002", false);
    draftChannel ??= await draftPipe.ConnectAsync(child, Current, CancellationToken.None);
    if (draftChannel == null || !Current() || !await Task.Run(authorized) || !Current())
        return ("上屏通道未就绪，草稿已保留。换过设备或运行时时请重开窗口。", false);
    return (await draftChannel.SubmitAsync(text, Current, CancellationToken.None)) switch
    {
        AppWindowDraftChannel.Result.Queued => ("\u5df2\u4ea4\u7ed9\u4e0a\u5c4f\u961f\u5217\uff1b\u8bf7\u770b\u624b\u673a\u7a97\u53e3\u786e\u8ba4\u3002\u63d0\u4ea4\u540e\u65b0\u7f16\u8f91\u7684\u5185\u5bb9\u672a\u6e05\u9664\u3002", true),
        AppWindowDraftChannel.Result.Unknown => ("无法确认上屏，草稿已保留，不会重发。", false),
        _ => ("未提交：请检查连接或文字长度，草稿已保留。", false)
    };
}
    async Task<bool> ConfirmLocalDraftAsync(Func<bool> stillActive)
    {
        bool Current() => stillActive() && localDraft?.IsActive == true && HasLocalDraft && CanSend();
        if (!draftEnterSupported || !Current() || !await Task.Run(authorized) || !Current()) return false;
        draftChannel ??= await draftPipe.ConnectAsync(child, Current, CancellationToken.None);
        if (draftChannel == null || !Current() || !await Task.Run(authorized) || !Current()) return false;
        return await draftChannel.ConfirmAsync(Current, CancellationToken.None) == AppWindowDraftChannel.Result.Queued;
    }
    bool HasLocalDraft => draftPipe != null;
    AppWindowLocalDraft localDraft;
    Button localDraftButton;

    void ToggleLocalDraft()
    {
        if(!HasLocalDraft || !CanSend()) return;
        if(localDraft?.IsVisible == true) { localDraft.Hide(); return; }
        localDraft ??= new AppWindowLocalDraft(owner);
        localDraft.SubmitDraft = SubmitLocalDraftAsync;
        localDraft.ForwardEnter = draftEnterSupported ? ConfirmLocalDraftAsync : null;
        localDraft.ForwardClear = stillActive =>
            Task.Run(() => HasLocalDraft && SendKey(NavigationKey.DraftClear, stillActive));
        localDraft.SavePlacement = () =>
        {
            if (GetWindowRect(localDraft.Handle, out Rect r))
                draftPlacement?.Save(System.Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom));
            savedDraftPosition = draftPlacement?.Load();
        };
        savedDraftPosition = draftPlacement?.Load();
        localDraft.Open(() =>
        {
            if (TryGetPresentedBounds(owner, out Rect bounds))
                PositionLocalDraft(bounds, opening:true);
        });
    }

    void PositionLocalDraft(Rect anchor, bool opening = false)
    {
        if (localDraft == null || (!opening && !localDraft.IsVisible) || localDraft.HasManualPlacement) return;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if(!GetMonitorInfo(MonitorFromWindow(owner,2),ref info)) return;
        int width = Math.Min(Math.Max(1,anchor.Right-anchor.Left),info.Work.Right-info.Work.Left);
        int height = Math.Min((int)Math.Round(170 * GetDpiForWindow(owner) / 96.0),info.Work.Bottom-info.Work.Top);
        int x = Math.Clamp(anchor.Left,info.Work.Left,info.Work.Right-width);
        int y = Math.Clamp(anchor.Bottom-height,info.Work.Top,info.Work.Bottom-height);
        if (opening && savedDraftPosition is { } saved)
        {
            var areas = WorkAreas(out int primary);
            var restored = draftPlacement.Restore(saved,
                new System.Drawing.Rectangle(x, y, width, height), areas, primary);
            x = restored.Left; y = restored.Top; width = restored.Width; height = restored.Height;
        }
        else if (savedDraftPosition != null)
        {
            // The default follows the owner only until a saved position exists.
            return;
        }
        if(!GetWindowRect(localDraft.Handle,out Rect current) ||
            current.Left!=x || current.Top!=y || current.Right-current.Left!=width || current.Bottom-current.Top!=height)
            SetWindowPos(localDraft.Handle,IntPtr.Zero,x,y,width,height,0x0004|0x0010);
    }
#endif

    bool SameWindow()
    {
        if (owner == IntPtr.Zero || child.HasExited ||
            GetWindowThreadProcessId(owner, out uint pid) == 0 || pid != (uint)child.Id) return false;
        return true;
    }

    bool CanTarget(int id) => primaryMirror ? id == 0 : id > 0;

    bool CanSend()
    {
        try
        {
            if (Volatile.Read(ref tracking) != 1 || !CanTarget(Volatile.Read(ref displayId)) ||
                Volatile.Read(ref disposed) != 0 || !SameWindow() || IsIconic(owner) || !IsWindowVisible(owner))
                return false;
            // Also decline while the tracker has unread changes or a disconnect,
            // before its background reader can update the connection state.
            var connection = tracker.Client;
            return connection != null && !connection.Poll(0, SelectMode.SelectRead);
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        { return false; }
    }

    void UpdateToolbar()
    {
        try
        {
            bool navigation = Volatile.Read(ref tracking) == 1 &&
                CanTarget(Volatile.Read(ref displayId));
            if (child.HasExited || (placement == null &&
                (Volatile.Read(ref tracking) == 0 || Volatile.Read(ref displayId) < 0)))
            { CloseToolbar(); return; }
            if (owner == IntPtr.Zero)
            {
                if (++tries > 62) { CloseToolbar(); return; }
                if (!navigation && placement == null) return;
                child.Refresh();
                if (!String.Equals(child.MainWindowTitle, ownerTitle, StringComparison.Ordinal)) return;
                owner = child.MainWindowHandle;
                if (owner == IntPtr.Zero) return;
                if (!SameWindow()) { CloseToolbar(); return; }
                InstallOwnerHooks();
                RestorePlacement();
            }
            if (!SameWindow()) { CloseToolbar(); return; }
#if WEA_LOCAL_DRAFT_PREVIEW && WEA_REVERSE_CLIPBOARD_PREVIEW
            if (reverseSession != null && !reverseChanging && !ReverseTargetCurrent())
                _ = StopReverseAsync();
#endif
            if (IsIconic(owner) || !IsWindowVisible(owner))
            {
#if WEA_LOCAL_DRAFT_PREVIEW
                localDraft?.Hide();
#endif
                if (toolbar != null && IsWindowVisible(toolbar.Handle)) ShowWindow(toolbar.Handle, 0);
                return;
            }
            ObservePlacement();
            if (!navigation)
            {
                if (toolbar != null && IsWindowVisible(toolbar.Handle)) ShowWindow(toolbar.Handle, 0);
                return;
            }
            if (!TryGetPresentedBounds(owner, out Rect windowRect)) return;
#if WEA_LOCAL_DRAFT_PREVIEW
            if(localDraftButton != null) localDraftButton.Visibility = HasLocalDraft ? Visibility.Visible : Visibility.Collapsed;
            if(HasLocalDraft) PositionLocalDraft(windowRect);
            else localDraft?.Hide();
#endif
            var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(MonitorFromWindow(owner, 2), ref monitor)) return;
            uint dpi = toolbar == null ? GetDpiForWindow(owner) : GetDpiForWindow(toolbar.Handle);
            bool showTelemetry = (Math.Min(windowRect.Bottom, monitor.Work.Bottom) -
                Math.Max(windowRect.Top, monitor.Work.Top)) * 96L >= (49 + 36 * ButtonCount) * Math.Max(96L, dpi);
            Rect bounds = PlaceToolbar(windowRect, monitor.Work, (int)dpi, ButtonCount, showTelemetry);
            if (bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top)
            {
                if (toolbar != null && IsWindowVisible(toolbar.Handle)) ShowWindow(toolbar.Handle, 0);
                return;
            }
            if (toolbar == null) CreateToolbar(bounds);
            navigationTelemetry.Visibility = showTelemetry ? Visibility.Visible : Visibility.Collapsed;
            if (showTelemetry) RefreshNavigationTelemetry();
            var handle = toolbar.Handle;
            if (!IsWindowVisible(handle) || !GetWindowRect(handle, out Rect previous) ||
                previous.Left != bounds.Left || previous.Top != bounds.Top ||
                previous.Right != bounds.Right || previous.Bottom != bounds.Bottom)
                SetWindowPos(handle, IntPtr.Zero, bounds.Left, bounds.Top, bounds.Right - bounds.Left,
                    bounds.Bottom - bounds.Top, 0x0004 | 0x0010 | 0x0040);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        { CloseToolbar(); }
    }

    bool TryReadNormalPlacement(out System.Drawing.Rectangle bounds)
    {
        bounds = default;
        if (placement == null || !IsWindowVisible(owner) || IsIconic(owner) || IsZoomed(owner) ||
            !GetWindowRect(owner, out var rect)) return false;
        bounds = System.Drawing.Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        return bounds.Width >= 80 && bounds.Height >= 80;
    }

    static System.Drawing.Rectangle[] WorkAreas(out int primary)
    {
        var screens = System.Windows.Forms.Screen.AllScreens;
        primary = Math.Max(0, Array.FindIndex(screens, s => s.Primary));
        return screens.Select(s => s.WorkingArea).ToArray();
    }

    void RestorePlacement()
    {
        if (!TryReadNormalPlacement(out var current)) return;
        var target = placement.Restore(remembered, current, WorkAreas(out int primary), primary);
        if (current != target)
            SetWindowPos(owner, IntPtr.Zero, target.X, target.Y, target.Width, target.Height,
                0x0004 | 0x0010 | 0x0200 | (target.Size == current.Size ? 0x0001u : 0u));
        if (TryReadNormalPlacement(out var after)) observedPlacement = after;
    }

    void ObservePlacement()
    {
        if (movingOwner || !TryReadNormalPlacement(out var current)) return;
        if (observedPlacement != current)
        {
            bool previouslyVisible = observedPlacement.HasValue;
            observedPlacement = current;
            pendingPlacement = previouslyVisible && AppWindowPlacement.IsVisibleNormalBounds(current, WorkAreas(out _)) ?
                current : null;
            placementChangedAt = Environment.TickCount64;
        }
        else if (pendingPlacement.HasValue && Environment.TickCount64 - placementChangedAt >= 400) FlushPlacement();
    }

    void FlushPlacement()
    {
        if (pendingPlacement is not { } bounds) return;
        pendingPlacement = null;
        if (AppWindowPlacement.IsVisibleNormalBounds(bounds, WorkAreas(out _))) placement?.Save(bounds);
    }

    void InstallOwnerHooks()
    {
        ownerEvent = OnOwnerEvent;
        uint pid = (uint)child.Id;
        // Out-of-context delivery avoids injecting code into scrcpy. Register
        // only its process, then require the exact owner HWND in the callback.
        locationHook = SetWinEventHook(0x800B, 0x800B, IntPtr.Zero, ownerEvent, pid, 0, 0);
        visibilityHook = SetWinEventHook(0x8001, 0x8003, IntPtr.Zero, ownerEvent, pid, 0, 0);
        stateHook = SetWinEventHook(0x000A, 0x0017, IntPtr.Zero, ownerEvent, pid, 0, 0);
        if (locationHook != IntPtr.Zero) timer.Interval = TimeSpan.FromMilliseconds(650);
    }

    void OnOwnerEvent(IntPtr hook, uint eventId, IntPtr hwnd, int obj, int childId, uint thread, uint time)
    {
        if (hwnd != owner || obj != 0 || childId != 0 || Volatile.Read(ref disposed) != 0 ||
            eventId is not (0x800B or 0x8001 or 0x8002 or 0x8003 or 0x000A or 0x000B or 0x0016 or 0x0017))
            return;
        if (eventId == 0x000A) movingOwner = true;
        if (eventId == 0x000B) { movingOwner = false; ObservePlacement(); FlushPlacement(); }
        var dispatcher = timer?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted ||
            Interlocked.Exchange(ref ownerUpdateQueued, 1) != 0) return;
        dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            Interlocked.Exchange(ref ownerUpdateQueued, 0);
            if (Volatile.Read(ref disposed) == 0) UpdateToolbar();
        }));
    }

    static bool TryGetPresentedBounds(IntPtr hwnd, out Rect bounds)
    {
        if (!GetWindowRect(hwnd, out bounds)) return false;
        // Remove the invisible resize frame so the strip meets the actual
        // bottom edge. When DWM and caller coordinates differ (DPI
        // virtualization), retain the caller-coordinate window rectangle.
        if (DwmGetWindowAttribute(hwnd, 9, out Rect frame, Marshal.SizeOf<Rect>()) == 0 &&
            Math.Abs(frame.Left - bounds.Left) <= 24 && Math.Abs(frame.Top - bounds.Top) <= 24 &&
            Math.Abs(frame.Right - bounds.Right) <= 24 && Math.Abs(frame.Bottom - bounds.Bottom) <= 24 &&
            frame.Right > frame.Left && frame.Bottom > frame.Top)
            bounds = frame;
        return true;
    }

#if WEA_LOCAL_DRAFT_PREVIEW
    int ButtonCount => (primaryMirror ? 4 : appPackage != null ? 3 : 2) + (HasLocalDraft ? 1 : 0)
#if WEA_REVERSE_CLIPBOARD_PREVIEW
        + (reverseDevice != Guid.Empty ? 1 : 0)
#endif
        ;
#if WEA_REVERSE_CLIPBOARD_PREVIEW
    const int MaxToolbarButtons = 6;
#else
    const int MaxToolbarButtons = 5;
#endif
#else
    int ButtonCount => primaryMirror ? 4 : appPackage != null ? 3 : 2;
    const int MaxToolbarButtons = 4;
#endif

    internal static Rect PlaceToolbar(Rect anchor, Rect work, int dpi, int buttons, bool telemetry = false)
    {
        dpi = dpi > 0 ? dpi : 96;
        int Px(int value) => (value * dpi + 48) / 96;
        int top = Math.Max(anchor.Top, work.Top);
        int bottom = Math.Min(anchor.Bottom, work.Bottom);
        int visibleWidth = Math.Min(anchor.Right, work.Right) - Math.Max(anchor.Left, work.Left);
        if (visibleWidth <= 0 || bottom <= top) return default;
        int width = Math.Min(Px(46), visibleWidth);
        int height = Math.Min(Px(9 + 36 * Math.Clamp(buttons, 2, MaxToolbarButtons) + (telemetry ? 40 : 0)), bottom - top);
        bottom -= Math.Min(Px(30), bottom - top - height);

        // Keep the original viewport height: the narrow vertical strip sits
        // outside its visible lower left edge. Only when the monitor runs out
        // of left margin do we keep the buttons reachable inside that edge.
        int left = anchor.Left - width;
        if (left < work.Left) left = Math.Max(anchor.Left, work.Left);
        left = Math.Clamp(left, work.Left, work.Right - width);
        return new Rect { Left = left, Top = bottom - height, Right = left + width, Bottom = bottom };
    }
    void CreateToolbar(Rect bounds)
    {
        // Owned native dock: no separate caption, taskbar item, activation or
        // WPF top-level tracking minimum. It meets the visible lower left edge.
        var parameters = new HwndSourceParameters("\u865A\u62DF\u7A97\u53E3\u5BFC\u822A")
        {
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP
            ExtendedWindowStyle = 0x00000080 | 0x08000000, // WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
            UsesPerPixelTransparency = true,
            ParentWindow = owner,
            PositionX = bounds.Left, PositionY = bounds.Top,
            Width = bounds.Right - bounds.Left, Height = bounds.Bottom - bounds.Top
        };
        var panel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        var style = DockButtonStyle();
        panel.Children.Add(MakeNavigationTelemetry());
#if WEA_LOCAL_DRAFT_PREVIEW
        var draft = MakeDockButton("\u672C\u5730\u8F93\u5165\u6846",
            "M3,6 H17 Q18,6 18,7 V13 Q18,14 17,14 H3 Q2,14 2,13 V7 Q2,6 3,6 Z M5,9 H6 M9.5,9 H10.5 M14,9 H15 M6.5,11.5 H13.5", AppWindowLocalDraft.CurrentKeyboardHint);
        draft.ToolTipOpening += (_,_)=>draft.ToolTip = AppWindowLocalDraft.CurrentKeyboardHint;
        draft.Click += (_,_)=>ToggleLocalDraft();
        localDraftButton = draft;
        draft.Visibility = HasLocalDraft ? Visibility.Visible : Visibility.Collapsed;
        panel.Children.Add(draft);
#if WEA_REVERSE_CLIPBOARD_PREVIEW
        if (HasReverse) panel.Children.Add(ConfigureReverseButton(MakeDockButton("接收手机文字", "M5,5 H15 V16 H5 Z M8,5 V3 H12 V5 M8,10 H12 M8,13 H12", "仅在此已配对镜像会话内接收新文字；退出即停。")));
#endif
#endif
        if (!primaryMirror && appPackage != null)
            AddButton(reopenWindow == null ? "\u6062\u590D APP" : "\u91CD\u5F00\u6B64 APP \u7A97\u53E3", NavigationKey.ReopenApp,
                "M14,6 A5,5 0 1 0 15,12 M14,3 V7 H10",
                reopenWindow == null ? "\u6062\u590D APP\uff08\u5728\u5F53\u524D\u865A\u62DF\u5C4F\u91CD\u65B0\u542F\u52A8\uff09" :
                    "\u91CD\u5F00\u6B64 APP \u7A97\u53E3\uff08\u4E0D\u7ED3\u675F\u624B\u673A\u7AEF APP\uff09");
        AddButton("\u83DC\u5355", NavigationKey.Menu, "M5,6 H15 M5,10 H15 M5,14 H15",
            "\u83DC\u5355\uff08\u90E8\u5206 APP \u4E0D\u652F\u6301 Android \u83DC\u5355\u952E\uff09");
        if (primaryMirror)
        {
            AddButton("\u6700\u8FD1\u4EFB\u52A1", NavigationKey.Recents, "M5,8 H12 Q13,8 13,9 V14 Q13,15 12,15 H5 Q4,15 4,14 V9 Q4,8 5,8 Z M8,5 H15 Q16,5 16,6 V12");
            AddButton("\u4E3B\u9875", NavigationKey.Home, "M8,5 H12 Q15,5 15,8 V12 Q15,15 12,15 H8 Q5,15 5,12 V8 Q5,5 8,5 Z");
        }
        AddButton("\u8FD4\u56DE", NavigationKey.Back, "M12,5 L7,10 L12,15");
        toolbar = new HwndSource(parameters) { SizeToContent = SizeToContent.Manual };
        toolbar.CompositionTarget.BackgroundColor = Colors.Transparent;
        toolbar.RootVisual = new Border
        {
            Background = CreateDockBackground(),
            BorderBrush = CreateDockBorder(),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Child = panel
        };
        void AddButton(string label, NavigationKey key, string path, string tip = null)
        {
            var button = MakeDockButton(label, path, tip);
            button.Click += async (_, _) => await Navigate(button, key);
            panel.Children.Add(button);
        }

        Button MakeDockButton(string label, string path, string tip = null)
        {
            var glyph = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(path), Width = 20, Height = 20, Stretch = Stretch.None,
                Stroke = new SolidColorBrush(Color.FromRgb(240, 245, 251)), StrokeThickness = 1.8,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round, IsHitTestVisible = false
            };
            var button = new Button
            {
                Content = glyph, Style = style, Width = 38, Height = 34, Margin = new Thickness(0, 1, 0, 1),
                ToolTip = tip ?? label
            };
            AutomationProperties.SetName(button, label);
            return button;
        }
    }

    internal static Brush CreateDockBackground() =>
        new LinearGradientBrush(Color.FromArgb(198, 38, 44, 54), Color.FromArgb(223, 25, 30, 38),
            new Point(0, 0), new Point(1, 1));

    internal static Brush CreateDockBorder() => new SolidColorBrush(Color.FromArgb(145, 160, 173, 196));

    internal static Style DockButtonStyle()
    {
        var border = new FrameworkElementFactory(typeof(Border), "surface");
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        AddTrigger(UIElement.IsMouseOverProperty, true, new SolidColorBrush(Color.FromArgb(118, 107, 130, 163)));
        AddTrigger(Button.IsPressedProperty, true, new SolidColorBrush(Color.FromArgb(176, 108, 140, 181)));
        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        return style;
        void AddTrigger(DependencyProperty property, bool value, Brush brush)
        {
            var trigger = new Trigger { Property = property, Value = value };
            trigger.Setters.Add(new Setter(Border.BackgroundProperty, brush, "surface"));
            template.Triggers.Add(trigger);
        }
    }
    async Task Navigate(Button button, NavigationKey key)
    {
        if (!CanSend() || Interlocked.Exchange(ref pending, 1) != 0) return;
        object originalTip = button.ToolTip;
        button.IsEnabled = false;
        try
        {
            bool sent = key == NavigationKey.ReopenApp && reopenWindow != null
                ? await ReopenOwnedWindowAsync() : await Task.Run(() => SendKey(key));
            if (!sent)
                button.ToolTip = key == NavigationKey.ReopenApp && reopenWindow != null
                    ? "\u672A\u91CD\u5F00\uFF1A\u8BF7\u786E\u8BA4\u539F\u8FDE\u63A5\u4ECD\u6709\u6548"
                    : "\u672A\u53D1\u9001\uff1A\u8BF7\u786E\u8BA4 Android 10+ \u4E14\u539F\u8FDE\u63A5\u4ECD\u6709\u6548";
            else
                button.ToolTip = originalTip;
        }
        finally { Interlocked.Exchange(ref pending, 0); button.IsEnabled = true; }
    }

    async Task<bool> ReopenOwnedWindowAsync()
    {
        try
        {
            if (reopenWindow == null || primaryMirror || appPackage == null || !CanSend() ||
                !await Task.Run(authorized) || !CanSend()) return false;
            // Reopening can close this HWND and trigger toolbar disposal. Hold a
            // separate process object for the originally confirmed child only.
            using var original = Process.GetProcessById(child.Id);
            if (original.StartTime != child.StartTime || original.HasExited || !CanSend()) return false;
            return await reopenWindow(original);
        }
        catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return false; }
    }

    bool SendKey(NavigationKey action, Func<bool> stillActive = null)
    {
        try
        {
            if (((action == NavigationKey.DraftClear) && stillActive == null) ||
                stillActive?.Invoke() == false || !CanSend() || !authorized()) return false;
            using var socket = new TcpClient(AddressFamily.InterNetwork);
            if (!socket.ConnectAsync(IPAddress.Loopback, 5037).Wait(500)) return false;
            socket.ReceiveTimeout = socket.SendTimeout = 750;
            using var stream = socket.GetStream();
            SendRequest(stream, "host:transport-id:" + epoch.ToString(CultureInfo.InvariantCulture));
            ExpectOkay(stream);
            int id = Volatile.Read(ref displayId);
            if (!CanTarget(id) || !CanSend()) return false;
            var command = BuildShellCommand(primaryMirror, id, action, appPackage);
            if (command == null || stillActive?.Invoke() == false) return false;
            SendRequest(stream, command);
            ExpectOkay(stream);
            var header = new byte[5];
            int budget = 4096;
            var recoveryOutput = action == NavigationKey.ReopenApp ? new StringBuilder() : null;
            while (budget >= 0)
            {
                stream.ReadExactly(header);
                int size = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
                if (size < 0 || size > budget) return false;
                var payload = new byte[size];
                stream.ReadExactly(payload);
                if (header[0] == 3)
                    return size == 1 && payload[0] == 0 &&
                        (recoveryOutput == null || !RecoveryReportedFailure(recoveryOutput.ToString()));
                if ((header[0] != 1 && header[0] != 2) || size == 0) return false;
                recoveryOutput?.Append(Encoding.UTF8.GetString(payload));
                budget -= size;
            }
        }
        catch (Exception error) when (error is IOException or SocketException or AggregateException or InvalidOperationException)
        { }
        return false;
    }

    static bool ValidPackage(string package) =>
        package is { Length: >= 3 and <= 255 } &&
        Regex.IsMatch(package, @"\A[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z][A-Za-z0-9_]*)+\z",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string BuildShellCommand(bool mirror, int id, NavigationKey action, string package)
    {
        if (mirror ? id != 0 : id <= 0) return null;
        const string shell = "shell,v2,raw:[ \"$(getprop ro.build.version.sdk)\" -ge 29 ] && ";
        string display = id.ToString(CultureInfo.InvariantCulture);
        if (action == NavigationKey.ReopenApp)
        {
            // Only an explicit click reopens the currently approved package on
            // this session's positive display. No force-stop, clear, or retry.
            if (mirror || !ValidPackage(package)) return null;
            return shell + "am start --display " + display +
                " -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -p " + package;
        }
#if WEA_LOCAL_DRAFT_PREVIEW
        if (action == NavigationKey.DraftClear)
        {
            // No deletion when the displayed command is unavailable; no alternate display or replay.
            return "shell,v2,raw:[ \"$(getprop ro.build.version.sdk)\" -ge 33 ] && " +
                "(input 2>&1 || true) | grep -q keycombination && " +
                "input -d " + display + " keycombination KEYCODE_CTRL_LEFT KEYCODE_A && " +
                "input -d " + display + " keyevent KEYCODE_DEL";
        }
#endif
        string key = action switch
        {
            NavigationKey.Menu => "KEYCODE_MENU",
            NavigationKey.Home when mirror => "KEYCODE_HOME",
            NavigationKey.Recents when mirror => "KEYCODE_APP_SWITCH",
            NavigationKey.Back => "KEYCODE_BACK",
            _ => null
        };
        return key == null ? null : shell + "input -d " + display + " keyevent " + key;
    }

    static bool RecoveryReportedFailure(string output) => output.Split('\n').Any(line =>
        line.TrimStart().StartsWith("Error", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("Exception", StringComparison.OrdinalIgnoreCase));

    static void SendRequest(Stream stream, string command)
    {
        var bytes = Encoding.ASCII.GetBytes(command);
        stream.Write(Encoding.ASCII.GetBytes(bytes.Length.ToString("X4", CultureInfo.InvariantCulture)));
        stream.Write(bytes);
    }
    static void ExpectOkay(Stream stream)
    {
        Span<byte> status = stackalloc byte[4];
        stream.ReadExactly(status);
        if (!status.SequenceEqual("OKAY"u8)) throw new IOException("ADB service rejected.");
    }

    void CloseToolbar()
    {
#if WEA_LOCAL_DRAFT_PREVIEW
        localDraft?.CloseWithOwner();
        localDraft = null;
#endif
        FlushPlacement();
        if (locationHook != IntPtr.Zero) { UnhookWinEvent(locationHook); locationHook = IntPtr.Zero; }
        if (visibilityHook != IntPtr.Zero) { UnhookWinEvent(visibilityHook); visibilityHook = IntPtr.Zero; }
        if (stateHook != IntPtr.Zero) { UnhookWinEvent(stateHook); stateHook = IntPtr.Zero; }
        if (timer != null)
        {
            timer.Stop();
            timer.Dispatcher.ShutdownStarted -= OnDispatcherShutdown;
            timer = null;
        }
        if (toolbar != null)
        {
            toolbar.Dispose();
            toolbar = null;
        }
        Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Volatile.Write(ref tracking, 0);
        tracker.Dispose();
#if WEA_LOCAL_DRAFT_PREVIEW
#if WEA_REVERSE_CLIPBOARD_PREVIEW
        ReverseWindowDisposed();
#endif
        draftPipe?.Dispose();
#endif
        child?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] internal struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int command);
    delegate void WinEventProc(IntPtr hook, uint eventId, IntPtr hwnd, int obj, int childId, uint thread, uint time);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc callback, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, uint attribute, out Rect frame, int size);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
