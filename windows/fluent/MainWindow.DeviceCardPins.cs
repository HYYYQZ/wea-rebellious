using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Wea.Core;

namespace Wea.App;

public partial class MainWindow
{
    readonly DeviceCardPins pinStore = new();
    readonly AppAppearanceStore appAppearance = AppAppearanceStore.ForCurrentUser();
    CardNotificationTarget pinTarget;
    string[] pinnedPackages = Array.Empty<string>();
    Dictionary<string, AppEntry> cardCatalog;
    Task cardCatalogLoad;
    string cardPinIssue;
    HashSet<string> cardAdaptiveApps = new(StringComparer.Ordinal);
    bool cardPinLaunching;

    bool IsPinTargetCurrent(CardNotificationTarget target) =>
        !exiting && IsVisible && !readOnlyDeviceRefresh && target == GetAuthenticatedCardTarget();

    void UpdateCardPins()
    {
        var target = readOnlyDeviceRefresh ? null : GetAuthenticatedCardTarget();
        if (target == pinTarget) return;
        pinTarget = target;
        cardCatalog = null;
        cardCatalogLoad = null;
        cardPinIssue = null;
        cardAdaptiveApps.Clear();
        pinnedPackages = Array.Empty<string>();
        if (target != null)
        {
            try { pinnedPackages = pinStore.Load(target.DeviceId); }
            catch (Exception) { cardPinIssue = "无法读取常用 APP，未改动原设置。"; }
        }
        RenderCardPins();
        // No background catalogue call on a fresh install with no shortcuts.
        if (target != null && IsPinTargetCurrent(target) &&
            pinnedPackages.Any(package => appAppearance.Get(target.DeviceId, package)?.Label == null ||
                appAppearance.Get(target.DeviceId, package)?.IconPng == null))
            BeginCardCatalogLoad(target);
    }

    void RenderCardPins()
    {
        if (deviceCard == null) return;
        var target = pinTarget;
        var launchEnabled = target != null && !cardPinLaunching && IsPinTargetCurrent(target);
        bool manage = target != null && cardPinIssue == null && IsPinTargetCurrent(target);
        if (manage)
        {
            try { cardAdaptiveApps = new HashSet<string>(pinStore.LoadAdaptive(target.DeviceId), StringComparer.Ordinal); }
            catch (Exception) { cardAdaptiveApps.Clear(); }
        }
        var tiles = pinnedPackages.Select(package =>
        {
            var app = CachedPinAppearance(target, package);
            bool adaptive = cardAdaptiveApps.Contains(package);
            bool missing = target!=null&&IsManagedPackageMissing(target.DeviceId,package);
            return new CardAppTile(package, app?.Label ?? package, ReadCardIcon(app?.IconPng),
                launchEnabled&&!missing ? () => LaunchCardApp(target, package) : null,
                missing ? "\u5E94\u7528\u5DF2\u5378\u8F7D\uFF0C\u5FEB\u6377\u65B9\u5F0F\u5DF2\u4FDD\u7559" : !launchEnabled ? "\u8BBE\u5907\u5C1A\u672A\u5C31\u7EEA\u6216\u6B63\u5728\u542F\u52A8" : "\u6838\u5BF9\u5DF2\u5B89\u88C5\u5E94\u7528\u540E\u6253\u5F00 " + (app?.Label ?? package),
                manage ? () => ChangePinOrder(target, package, null, false) : null, adaptive,
                manage ? () => SetCardAppAdaptive(target, package, !adaptive) : null,
                launchEnabled && manage && !missing ? () => SendCardAppShortcut(target, package) : null,
                manage && !missing ? () => ReadCardAppAudio(target, package) : null,
                manage && !missing ? () => ToggleCardAppAudio(target, package) : null);
        }).ToArray();
        deviceCard.UpdatePins(tiles,
            cardPinIssue ?? (target == null ? "\u8BF7\u8FDE\u63A5\u5DF2\u914D\u5BF9\u8BBE\u5907" :
                tiles.Length == 0 ? "\u5728\u300C\u5E94\u7528\u7BA1\u7406\u300D\u53F3\u952E\u6DFB\u52A0\u5E38\u7528 APP" : null),
            manage ? (source, anchor, after) => ChangePinOrder(target, source, anchor, after) : null);
    }

    async void SendCardAppShortcut(CardNotificationTarget target, string package)
    {
        bool Current() => IsPinTargetCurrent(target) && pinnedPackages.Contains(package, StringComparer.Ordinal) &&
            !IsManagedPackageMissing(target.DeviceId, package);
        if (target == null || !Current() || !DeviceCardPins.IsPackage(package) || !AppVisibility.Show(package, null, false)) return;
        try
        {
            var session = mqttPublicBus;
            var apps = await session.GetAsync(target.DeviceId, new[] { package }, preparationShutdown.Token);
            if (!Current()) return;
            if (apps == null || !apps.TryGetValue(package, out var metadata) || metadata?.HasLauncher != true)
            {
                MessageBox.Show(this, "\u672A\u786E\u8BA4\u8BE5\u5E94\u7528\u4ECD\u53EF\u542F\u52A8\uFF0C\u672A\u521B\u5EFA\u5FEB\u6377\u65B9\u5F0F\u3002",
                    "\u53D1\u9001\u5FEB\u6377\u65B9\u5F0F", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var app = AppEntry.Map(new[] { package }, apps).Single();
            var path = SendWindowsAppShortcut(target, app, Current);
            if (path != null && Current())
                MessageBox.Show(this, "\u5FEB\u6377\u65B9\u5F0F\u5DF2\u4FDD\u5B58\uFF1A\n" + path,
                    "\u53D1\u9001\u5FEB\u6377\u65B9\u5F0F", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception)
        {
            if (Current()) MessageBox.Show(this, "\u672A\u80FD\u4FDD\u5B58\u5FEB\u6377\u65B9\u5F0F\uFF1B\u8BF7\u68C0\u67E5\u8BBE\u5907\u8FDE\u63A5\u548C\u76EE\u6807\u6587\u4EF6\u5939\u3002",
                "\u53D1\u9001\u5FEB\u6377\u65B9\u5F0F", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    void ChangePinOrder(CardNotificationTarget target, string source, string anchor, bool after)
    {
        if (!IsPinTargetCurrent(target) || !pinnedPackages.Contains(source, StringComparer.Ordinal)) return;
        try { pinnedPackages = anchor == null ? pinStore.Remove(target.DeviceId, source) :
            pinStore.MoveRelative(target.DeviceId, source, anchor, after); }
        catch (Exception) { cardPinIssue = "\u672A\u80FD\u4FDD\u5B58\u5E38\u7528 APP \u6392\u5E8F"; }
        RenderCardPins();
    }

    void SetCardAppAdaptive(CardNotificationTarget target, string package, bool enabled)
    {
        if (!IsPinTargetCurrent(target) || !pinnedPackages.Contains(package, StringComparer.Ordinal)) return;
        try { pinStore.SetAdaptive(target.DeviceId, package, enabled); }
        catch (Exception) { cardPinIssue = "\u672A\u80FD\u4FDD\u5B58\u6392\u7248\u9996\u9009"; }
        RenderCardPins();
    }

    bool? ReadCardAppAudio(CardNotificationTarget target, string package)
    {
        if (!IsPinTargetCurrent(target) || !pinnedPackages.Contains(package, StringComparer.Ordinal) ||
            IsManagedPackageMissing(target.DeviceId, package)) return null;
        try { return pinStore.IsAudioForwardingEnabled(target.DeviceId, package); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
    }

    void ToggleCardAppAudio(CardNotificationTarget target, string package)
    {
        if (ReadCardAppAudio(target, package) is not bool enabled) return;
        try { pinStore.SetAudioForwarding(target.DeviceId, package, !enabled); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            MessageBox.Show(this, "\u672A\u80FD\u4FDD\u5B58\u97F3\u9891\u8BBE\u7F6E\u3002", "WEA", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    AppEntry CachedPinAppearance(CardNotificationTarget target, string package)
    {
        AppEntry current = null;
        cardCatalog?.TryGetValue(package, out current);
        var appearance = target == null ? null : appAppearance.Get(target.DeviceId, package,
            current == null ? null : new AppMetadata { Label = current.Label, IconPng = current.IconPng });
        return AppEntry.Map(new[] { package }, new Dictionary<string, AppMetadata> { [package] = appearance }).Single();
    }

    static ImageSource ReadCardIcon(byte[] png)
    {
        if (png == null) return null;
        try
        {
            using var data = new MemoryStream(png);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            // Keep the source pixels for the 36-DIP tile (45 physical pixels at 125%).
            // AppEntry.Map already checks the PNG header and dimensions. Only reduce large
            // sources to bound each decoded tile; do not upscale a small source here.
            const int maxDecodedEdge = 192;
            int width = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4));
            int height = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4));
            if (Math.Max(width, height) > maxDecodedEdge)
            {
                if (width >= height) bitmap.DecodePixelWidth = maxDecodedEdge;
                else bitmap.DecodePixelHeight = maxDecodedEdge;
            }
            bitmap.StreamSource = data;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception) { return null; }
    }

    Task BeginCardCatalogLoad(CardNotificationTarget target)
    {
        if (cardCatalogLoad is { IsCompleted: false }) return cardCatalogLoad;
        cardCatalogLoad = LoadCardCatalogAsync(target);
        return cardCatalogLoad;
    }

    async Task LoadCardCatalogAsync(CardNotificationTarget target)
    {
        var session = mqttPublicBus;
        var choice = new AppDeviceChoice { Transport = target.Transport, TransportId = target.Epoch };
        try
        {
            bool affirmed = await Task.Run(() => TryGetConfirmedDeviceIdentity(choice, out Guid identity, out _) && identity == target.DeviceId);
            if (!IsPinTargetCurrent(target)) return;
            if (!affirmed) { cardCatalog = null; return; }
            var identities = new DeviceIdentityRegistry();
            identities.RestoreDevice(target.DeviceId);
            identities.BindConfirmed(target.Transport, target.DeviceId);
            using var coordinator = new AppMetadataCoordinator(session, appMetadataCache);
            var catalog = await coordinator.LoadCatalogAsync(identities, target.Transport, preparationShutdown.Token);
            if (!IsPinTargetCurrent(target)) return;
            cardCatalog = catalog?.IsAvailable == true && !catalog.IsCached ?
                AppEntry.Map(catalog.Packages.ToList(), catalog.Metadata)
                    .Where(app => app.HasLauncher == true && DeviceCardPins.IsPackage(app.Package) &&
                        AppVisibility.Show(app.Package, null, false))
                    .GroupBy(app => app.Package, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal) : null;
            if (cardCatalog != null)
                await Task.Run(() => appAppearance.Save(target.DeviceId, catalog.Metadata));
        }
        catch (Exception)
        {
            if (IsPinTargetCurrent(target)) { cardCatalog = null; }
        }
        finally { if (IsPinTargetCurrent(target)) RenderCardPins(); }
    }

    async void LaunchCardApp(CardNotificationTarget target, string package)
    {
        bool StillSelected() => IsPinTargetCurrent(target) && pinnedPackages.Contains(package, StringComparer.Ordinal);
        if (cardPinLaunching || target == null || !DeviceCardPins.IsPackage(package) ||
            !AppVisibility.Show(package, null, false) || !StillSelected()) return;
        cardPinLaunching = true;
        RenderCardPins();
        try { await StartConfirmedAppAsync(target, package, StillSelected,cardAdaptiveApps.Contains(package)); }
        catch (Exception)
        {
            if (IsPinTargetCurrent(target))
                MessageBox.Show(this, "未能启动。请确认应用仍安装，并刷新目录或重连设备后再试。", "常用 APP", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally { cardPinLaunching = false; if (deviceCard != null) RenderCardPins(); }
    }

    CardNotificationTarget MatchConnectedAppTarget(AppDeviceChoice choice)
    {
        var target = readOnlyDeviceRefresh || exiting || !IsVisible ? null : GetAuthenticatedDeviceTarget(null);
        return choice != null && target != null &&
            StringComparer.Ordinal.Equals(choice.Transport, target.Transport) &&
            StringComparer.Ordinal.Equals(choice.TransportId, target.Epoch) ? target : null;
    }

    bool IsConfirmedLaunchTarget(CardNotificationTarget target)
    {
        var choice = new AppDeviceChoice { Transport = target.Transport, TransportId = target.Epoch };
        return TryGetConfirmedDeviceIdentity(choice, out Guid identity, out _) && identity == target.DeviceId;
    }

    bool IsLiveNavigationTarget(CardNotificationTarget target) =>
        IsConfirmedLaunchTarget(target) && Dispatcher.Invoke(() => !exiting && mqttPublicBus is { IsConnected:true } session &&
            session.DeviceId==target.DeviceId && StringComparer.Ordinal.Equals(session.Transport,target.Transport) &&
            ReferenceEquals(session.Connection,target.Connection));

    const long AppLaunchCacheMs = 60_000;
    readonly Dictionary<string, (AppMetadata App, long Until)> recentLaunchApps = new(StringComparer.Ordinal);
    CardNotificationTarget recentLaunchTarget;

    async Task<bool> StartConfirmedAppAsync(CardNotificationTarget target, string package, Func<bool> stillSelected, bool adaptive = false)
    {
        if (!DeviceCardPins.IsPackage(package) || !AppVisibility.Show(package, null, false) || !stillSelected())
            throw new InvalidOperationException();
        var session = mqttPublicBus;
        bool CanLaunch() => IsConfirmedLaunchTarget(target) && Dispatcher.Invoke(stillSelected);
        if (!await Task.Run(CanLaunch)) throw new InvalidOperationException();
        if (recentLaunchTarget != target)
        {
            recentLaunchTarget = target;
            recentLaunchApps.Clear();
        }
        if (!recentLaunchApps.TryGetValue(package, out var entry) || Environment.TickCount64 > entry.Until)
        {
            var metadata = await session.GetAsync(target.DeviceId, new[] { package }, preparationShutdown.Token);
            if (!stillSelected() || metadata == null || !metadata.TryGetValue(package, out var app) || app?.HasLauncher != true)
            {
                recentLaunchApps.Remove(package);
                throw new InvalidOperationException();
            }
            appMetadataCache.Put(target.DeviceId, metadata);
            await Task.Run(() => appAppearance.Save(target.DeviceId,
                new Dictionary<string, AppMetadata> { [package] = app }));
            if (!stillSelected()) throw new InvalidOperationException();
            if (recentLaunchApps.Count >= 128) recentLaunchApps.Clear();
            entry = (app, Environment.TickCount64 + AppLaunchCacheMs);
            recentLaunchApps[package] = entry;
        }
        var appearance = AppEntry.Map(new[] { package }, new Dictionary<string, AppMetadata>
            { [package] = appAppearance.Get(target.DeviceId, package, entry.App) }).Single();
        bool forwardAudio = pinStore.ShouldForwardAudio(target.DeviceId, package);
        var command = LaunchCommand.ForAppWindow(target.Transport, package, appearance.Label, forwardAudio);
        bool startedAdaptive = false;
        if (adaptive)
        {
            try
            {
                var workArea = System.Windows.Forms.Screen.FromHandle(
                    new System.Windows.Interop.WindowInteropHelper(this).Handle).WorkingArea;
                var bounds = VisualTreeHelper.GetDpi(this);
                var metrics = await Task.Run(() =>
                {
                    if (!CanLaunch()) throw new InvalidOperationException();
                    return AdbHostDiscovery.ReadMainDisplayMetrics(target.Epoch);
                });
                if (!stillSelected()) throw new InvalidOperationException();
                command = LaunchCommand.ForAdaptiveAppWindow(target.Transport, package, appearance.Label, metrics,
                    (int)(workArea.Width / bounds.DpiScaleX) - 64, (int)(workArea.Height / bounds.DpiScaleY) - 96, forwardAudio);
                startedAdaptive = true;
            }
            catch (Exception error) when (error is IOException or TimeoutException or InvalidOperationException or
                                          ArgumentException or System.Net.Sockets.SocketException)
            {
                // Geometry failure can fall back visually, never bypassing the final target check.
                if (!stillSelected()) throw;
            }
        }
        long expires = Math.Min(Environment.TickCount64 + 15000, entry.Until);
        await Task.Run(() => Wea.Fluent.ApplicationLaunch.StartShortcut(
            command,
            () => Environment.TickCount64 <= expires && CanLaunch() && Environment.TickCount64 <= expires, appearance.IconPng,
            canNavigate: () => IsLiveNavigationTarget(target), transportEpoch: target.Epoch, opened: process => ObserveScreenWindow(target,process), placementDeviceId: target.DeviceId));
        return startedAdaptive;
    }

    static string MirrorTextDisabledFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WEA", "mirror-text-disabled-v1");
    bool mirrorTextDisabledThisRun;

    bool MirrorTextEnabled()
    {
        if (mirrorTextDisabledThisRun) return false;
        try { _ = File.GetAttributes(MirrorTextDisabledFile); return false; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    void SetMirrorTextEnabled(bool enabled)
    {
        mirrorTextDisabledThisRun = !enabled;
        string path = MirrorTextDisabledFile;
        if (enabled) { if (Directory.Exists(Path.GetDirectoryName(path))) File.Delete(path); }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using var marker = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        }
    }

    bool? ReadCardMirrorAudio()
    {
        var target = GetAuthenticatedCardTarget();
        if (target == null || !IsPinTargetCurrent(target)) return null;
        try { return pinStore.IsMirrorAudioEnabled(target.DeviceId); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
    }

    void ToggleCardMirrorAudio()
    {
        var target = GetAuthenticatedCardTarget();
        if (target == null || !IsPinTargetCurrent(target) || ReadCardMirrorAudio() is not bool enabled) return;
        try { pinStore.SetMirrorAudio(target.DeviceId, !enabled); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            MessageBox.Show(this, "未能保存音频设置。", "WEA", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    bool cardMirrorStarting;
    System.Diagnostics.Process nativeClipboardMirror;
    async void StartCardMirror()
    {
        var target = GetAuthenticatedCardTarget();
        if (cardMirrorStarting || target == null || !IsPinTargetCurrent(target)) return;
        cardMirrorStarting = true;
        target.Card.UpdateMirror(false);
        try
        {
            bool nativeClipboard = false;
            if (ScrcpyApplicationLauncher.DeclaresNativeTextClipboard(Path.Combine(AppContext.BaseDirectory, "scrcpy-test-manifest.json")))
            {
                if (nativeClipboardMirror != null && nativeClipboardMirror.HasExited)
                {
                    nativeClipboardMirror.Dispose();
                    nativeClipboardMirror = null;
                }
                nativeClipboard = nativeClipboardMirror == null && MirrorTextEnabled();
            }
            bool forwardAudio = ReadCardMirrorAudio() == true;
            long expires = Environment.TickCount64 + 15000;
            await Task.Run(() => Wea.Fluent.ApplicationLaunch.StartMirror(target.Transport, target.Epoch, target.DeviceId, () =>
                Environment.TickCount64 <= expires && IsConfirmedLaunchTarget(target) &&
                Dispatcher.Invoke(() => IsPinTargetCurrent(target)) && Environment.TickCount64 <= expires,
                () => IsConfirmedLaunchTarget(target), process =>
                {
                    if (nativeClipboard)
                        {
                            var tracked = System.Diagnostics.Process.GetProcessById(process.Id);
                            _ = tracked.SafeHandle;
                            if (tracked.StartTime == process.StartTime) nativeClipboardMirror = tracked;
                            else tracked.Dispose();
                        }
                    ObserveScreenWindow(target,process);
                }, () => IsPinTargetCurrent(target), nativeClipboard, forwardAudio));
        }
        catch (Exception)
        {
            if (IsPinTargetCurrent(target))
                MessageBox.Show(this, "\u672A\u80FD\u542F\u52A8\u5C4F\u5E55\u955C\u50CF\u3002\u8BF7\u786E\u8BA4\u624B\u673A\u4ECD\u5DF2\u8FDE\u63A5\uFF0C\u5E76\u4FDD\u7559\u5B8C\u6574\u89E3\u538B\u7684\u7EC4\u4EF6\u3002", "WEA", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            cardMirrorStarting = false;
            deviceCard?.UpdateMirror(GetAuthenticatedCardTarget() != null && !readOnlyDeviceRefresh);
        }
    }

}