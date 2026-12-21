using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Wea.App;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Contains("--clipboard-image-probe")) return ClipboardImageProbe.Run();
        if (args.Contains("--clipboard-auto-probe")) return ClipboardAutoProbe.Run().GetAwaiter().GetResult();
        var testRoot = Path.Combine(Path.GetTempPath(), "wea-clipboard-test-" + Guid.NewGuid().ToString("N"));
        var phoneA = Guid.NewGuid(); var phoneB = Guid.NewGuid();
        var prefs = new ClipboardAutoPreference(testRoot);
        Check(!prefs.IsEnabled(Guid.Empty) && !prefs.IsEnabled(phoneA), "unpaired and first-use default off");
        prefs.SetEnabled(phoneA, true);
        Check(new ClipboardAutoPreference(testRoot).IsEnabled(phoneA), "cold restart remembers an explicit opt-in");
        Check(!new ClipboardAutoPreference(testRoot).IsEnabled(phoneB), "different pairing never inherits opt-in");
        prefs.SetEnabled(phoneB, true);
        prefs.SetEnabled(phoneA, false);
        var reopened = new ClipboardAutoPreference(testRoot);
        Check(!reopened.IsEnabled(phoneA) && reopened.IsEnabled(phoneB), "explicit off survives a restart and is isolated");
        var invalidMarker = Path.Combine(testRoot, phoneA.ToString("N") + ".enabled");
        File.WriteAllText(invalidMarker, "partial");
        Check(!reopened.IsEnabled(phoneA), "invalid marker is never an opt-in");
        reopened.SetEnabled(phoneA, false);
        reopened.SetEnabled(phoneB, false);
        Directory.Delete(testRoot);
        var logoTap = new LogoTapGate();
        Check(!logoTap.ConsumeDouble(), "double click cannot fire without first pointer click");
        logoTap.ScheduleSingle();
        Check(logoTap.ConsumeDouble() && !logoTap.ExpireSingle(), "double click cancels queued navigation");
        logoTap.ScheduleSingle();
        Check(logoTap.ExpireSingle() && !logoTap.ExpireSingle(), "single click navigates exactly once");
        logoTap.ScheduleSingle(); logoTap.Cancel();
        Check(!logoTap.ExpireSingle(), "keyboard navigation or unloading clears queued pointer navigation");
        var application = new Application();
        application.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ThemesDictionary { Theme = Wpf.Ui.Appearance.ApplicationTheme.Dark });
        application.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ControlsDictionary());
        int appClicks = 0, bridgeClicks = 0, advancedClicks = 0, clipboardClicks = 0; bool? mirrorAudio=false;
        var settings = new StackPanel();
        settings.Children.Add(new TextBlock { Text = "测试：这里保留既有配对操作", Foreground = Brushes.White });
        var card = new DeviceCardView(new ComboBox { Visibility = Visibility.Collapsed }, settings, () => appClicks++, () => bridgeClicks++,
            openNotificationSettings: () => advancedClicks++, toggleClipboard: () => clipboardClicks++, openClipboardSettings: () => { }, openMirror: () => {},
            readMirrorAudio: () => mirrorAudio, toggleMirrorAudio: () => mirrorAudio = !mirrorAudio);
        var wirelessButton=Nodes<Button>(card).Single(b=>AutomationProperties.GetAutomationId(b)=="deviceCardWirelessDisconnect");
        var clipButton=Nodes<Button>(card).Single(b=>AutomationProperties.GetAutomationId(b)=="deviceCardClipboard");
        var quickActions=(Panel)wirelessButton.Parent;
        Check(wirelessButton.Visibility==Visibility.Collapsed && quickActions.Children.IndexOf(wirelessButton)==quickActions.Children.IndexOf(clipButton)+1,
            "USB and unconnected cards hide the disconnect button next to clipboard");
        card.UpdateWirelessDisconnect(true,false);
        Check(wirelessButton.Visibility==Visibility.Visible&&wirelessButton.IsEnabled &&
            ((SolidColorBrush)((System.Windows.Shapes.Path)wirelessButton.Content).Stroke).Color == Color.FromRgb(0xFF,0x8D,0x3C),
            "authenticated wireless cards show orange disconnect");
        card.UpdateWirelessDisconnect(true,true);
        Check(!wirelessButton.IsEnabled,"busy wireless card disallows a second disconnect");
        card.UpdateWirelessDisconnect(false,false);
        Check(wirelessButton.Visibility==Visibility.Collapsed,"returning to USB removes wireless disconnect");
        var sample = DeviceTelemetry.Parse("level=21\nscale=40\nstatus=2\nwifi=-61\ncell=3");
        Check(sample == new DeviceTelemetrySnapshot(53, true, 3, -61), "telemetry reads normalized live fields");
        var compact = DeviceTelemetry.FormatCompact(sample);
        Check(compact.Radio == "M3 W3" && compact.Battery == "53%\u26A1" &&
            compact.Detail.Contains("-61 dBm"), "navigation telemetry renders same sample with exact tooltip");
        var nr = DeviceTelemetry.Parse("cell=3\ncellRat=53\ncell=3\ncellRat=53");
        Check(DeviceTelemetry.CellularBadge(nr) == "5G" && DeviceTelemetry.FormatCompact(nr).Detail.Contains("5G"),
            "NR badge and accessibility detail follow the valid paired signal row");
        Check(DeviceTelemetry.CellularBadge(DeviceTelemetry.Parse("cell=2\ncellRat=42")) == "4G", "LTE badge from paired level");
        var bothRat = DeviceTelemetry.Parse("cell=3\ncellRat=53\ncell=3\ncellRat=43");
        Check(bothRat.CellularLevel == 3 && DeviceTelemetry.CellularBadge(bothRat) == "", "same-level LTE/NR conflict hides badge only");
        Check(DeviceTelemetry.CellularBadge(DeviceTelemetry.Parse("cell=3\ncellRat=53\ncellRat=3")) == "", "other primary RAT conflicts with NR");
        Check(DeviceTelemetry.CellularBadge(DeviceTelemetry.Parse("cell=3\ncellRat=54")) == "" &&
              DeviceTelemetry.CellularBadge(DeviceTelemetry.Parse("cellRat=53")) == "", "unmatched rating never yields a badge");
        Check(DeviceTelemetry.CellularBadge(DeviceTelemetry.Parse("cell=0\ncellRat=50\ncell=3\ncellRat=43")) == "4G",
            "invalid modem rows never mask a valid paired LTE badge");
        const string dual = "cellPhone=0\ncell=4\ncellRat=54\ncellPhone=1\ncell=2\ncellRat=42\n";
        var selectedRadio = DeviceTelemetry.Parse(dual + "cellDefaultPhone=0\ncellDefaultSub=17\ncellActiveSub=17\n");
        Check(selectedRadio.CellularLevel == 4 && DeviceTelemetry.CellularBadge(selectedRadio) == "5G",
            "vendor-adjusted level and RAT come from the verified default data phone");
        var other = DeviceTelemetry.Parse(dual + "cellDefaultPhone=1\ncellDefaultSub=23\ncellActiveSub=23\n");
        Check(other.CellularLevel == 2 && DeviceTelemetry.CellularBadge(other) == "4G", "never prefer stronger secondary reading");
        var ambiguousRadio = DeviceTelemetry.Parse(dual + "cellDefaultPhone=0\ncellDefaultSub=17\ncellActiveSub=23\n");
        Check(ambiguousRadio.CellularLevel == null && ambiguousRadio.CellularState == RadioReading.Ambiguous,
            "active/default mismatch never guesses a SIM slot");
        var noSignal = DeviceTelemetry.Parse("cellPhone=0\ncell=0\ncellRat=50\ncellPhone=1\ncell=4\ncellRat=54\ncellDefaultPhone=0\ncellDefaultSub=17\ncellActiveSub=17\n");
        Check(noSignal.CellularLevel == null && DeviceTelemetry.CellularBadge(noSignal) == "", "missing selected signal never borrows other SIM");
        var unknown = DeviceTelemetry.FormatCompact(null);
        Check(unknown.Radio == "M\u2014 W\u2014" && unknown.Battery == "\u2014", "navigation telemetry never substitutes zeros");
        var invalid = DeviceTelemetry.Parse("level=200\nscale=100\nstatus=1\ncell=0\nwifi=-127");
        Check(invalid == new DeviceTelemetrySnapshot(null, null, null, null), "telemetry never invents an unavailable reading");
        var conflict = DeviceTelemetry.Parse("cell=2\ncell=4\nwifi=-60\nwifi=-61\nstatus=5");
        Check(conflict == new DeviceTelemetrySnapshot(null, false, null, null, RadioReading.Ambiguous, RadioReading.Ambiguous), "ambiguous signals and full-but-not-charging treated distinctly");
        var mixed = DeviceTelemetry.Parse("cell=0\ncell=3\nwifi=-127\nwifi=-55\ncellProbe=1\nwifiProbe=1");
        Check(mixed.CellularLevel == 3 && mixed.WifiDbm == -55, "unavailable secondary modem and RSSI do not mask valid samples");
        var diagnostics = DeviceTelemetry.Parse("cellProbe=3\nwifiProbe=2\nlevel=68\nscale=100\nstatus=2");
        Check(diagnostics.CellularState == RadioReading.AccessDenied && diagnostics.WifiState == RadioReading.NotConnected &&
            diagnostics.BatteryPercent == 68, "safe source reasons remain distinct from missing values");
        var disconnected = DeviceTelemetry.FormatCompact(diagnostics);
        Check(disconnected.Radio == "M\u2014" && !disconnected.Detail.Contains("Wi-Fi", StringComparison.Ordinal), "navigation hides Wi-Fi only when confirmed disconnected");
        Check(DeviceTelemetry.ShowWifi(null) && DeviceTelemetry.ShowWifi(sample) && !DeviceTelemetry.ShowWifi(diagnostics),
            "unknown and connected Wi-Fi remain visible while confirmed disconnection is hidden");
        card.UpdateTelemetry(diagnostics);
        Check(Nodes<SignalLevelGlyph>(card).Any(x => x.IsWifi && x.ToolTip is string tip && tip.StartsWith("Wi-Fi", StringComparison.Ordinal) &&
            x.Visibility == Visibility.Collapsed), "device card collapses the disconnected Wi-Fi icon");
        card.UpdateTelemetry(sample);
        Check(Nodes<SignalLevelGlyph>(card).Any(x => x.IsWifi && x.ToolTip is string tip && tip.StartsWith("Wi-Fi", StringComparison.Ordinal) &&
            x.Visibility == Visibility.Visible), "connected Wi-Fi icon returns without reopening the card");
        Check(Nodes<TextBlock>(card).Any(t => t.Text.StartsWith("53%", StringComparison.Ordinal)), "device card renders measured battery");
        var cellGlyph = Nodes<SignalLevelGlyph>(card).Single(x => !x.IsWifi);
        var wifiGlyph = Nodes<SignalLevelGlyph>(card).Single(x => x.IsWifi);
        Check(cellGlyph.Level == 3 && wifiGlyph.Level == 3 && DeviceTelemetry.WifiLevel(-126) == 1 &&
            DeviceTelemetry.WifiLevel(-55) == 4 && DeviceTelemetry.WifiLevel(-127) == null,
            "visual bars follow measured cellular levels and valid Wi-Fi RSSI tiers");
        card.UpdateTelemetry(new DeviceTelemetrySnapshot(null, false, 1, -76));
        Check(cellGlyph.Level == 1 && wifiGlyph.Level == 1, "weak reading lights only the first signal segment");
        card.UpdateTelemetry(null);
        Check(cellGlyph.Level == null && wifiGlyph.Level == null, "unknown signal leaves all segments inactive");
        Check(!Nodes<TextBlock>(card).Any(t => t.Text.StartsWith("53%", StringComparison.Ordinal)), "clearing device removes old reading");
        card.Update(null, 0, null, CardNotificationState.On);
        Check(Nodes<TextBlock>(card).Any(t => t.Text == "未发现在线设备"), "offline view");
        card.Update(null, 1, null, CardNotificationState.WaitingForBus, false, "Paired phone", "Reconnecting");
        Check(Nodes<TextBlock>(card).Any(t => t.Text == "Paired phone") &&
            Nodes<TextBlock>(card).Any(t => t.Text == "Reconnecting"), "offline card preserves its identity while retrying");
        var offlineBell = Nodes<Button>(card).Single(b => AutomationProperties.GetAutomationId(b) == "deviceCardNotification");
        offlineBell.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(offlineBell.IsEnabled && bridgeClicks == 0 && advancedClicks == 0,
            "offline bell exposes its menu without acting on left click");
        var advanced = offlineBell.ContextMenu.Items.OfType<MenuItem>().Single();
        Check(AutomationProperties.GetAutomationId(advanced) == "deviceCardNotificationAdvanced" &&
            Equals(advanced.Header, "\u9AD8\u7EA7\u9009\u9879") && advanced.IsEnabled,
            "bell context menu exposes the explicit advanced option even offline");
        advanced.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Check(bridgeClicks == 0 && advancedClicks == 1, "advanced choice navigates without toggling");
        var selected = new Wea.Core.AdbDevice { Model = "Xiaomi_15", State = "device" };
        card.Update(selected, 1, "设备服务就绪", CardNotificationState.On);
        Check(Nodes<TextBlock>(card).Any(t => t.Text == "Xiaomi 15"), "real model shown");
        var status = Nodes<StackPanel>(card).Single(x => AutomationProperties.GetAutomationId(x) == "deviceCardStatus");
        var statusButtons = status.Children.OfType<Button>().ToArray();
        var dock = Nodes<StackPanel>(card).Single(x => AutomationProperties.GetAutomationId(x) == "deviceCardSystemDock");
        var launchers = dock.Children.OfType<Button>().ToArray();
        Check(launchers.Length == 3 && launchers.All(b => b.Width == 64 && b.Height == 62 &&
            (b.Content is Grid layers ? layers.Children[0] : b.Content) is StackPanel { Children.Count: 2 } c &&
            c.Children[0] is System.Windows.Shapes.Path { Width: 24, Fill: not null } &&
            c.Children[1] is TextBlock caption && caption.Text == AutomationProperties.GetName(b) &&
            b.Style != statusButtons[0].Style), "system dock has three labeled icon buttons with a matching accessible name");
        var mirrorButton = launchers.Single(b => AutomationProperties.GetAutomationId(b)=="deviceCardMirror");
        var mirrorItem = (AppToggleMenuItem)mirrorButton.ContextMenu.Items[0];
        var mirrorBadge = Nodes<Border>(mirrorButton).Single(b=>AutomationProperties.GetAutomationId(b)=="deviceCardMirrorAudioBadge");
        card.UpdateMirror(true);
        Check(mirrorItem.IsEnabled && !mirrorItem.Active && mirrorBadge.Visibility==Visibility.Collapsed,"mirror audio starts off with no badge");
        mirrorItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Check(mirrorAudio==true && mirrorItem.Active && mirrorBadge.Visibility==Visibility.Visible,"mirror audio toggle marks the launcher");
        mirrorItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Check(mirrorAudio==false && !mirrorItem.Active && mirrorBadge.Visibility==Visibility.Collapsed,"mirror audio badge disappears on opt-out");
        mirrorAudio=null; card.UpdateMirror(false);
        Check(!mirrorItem.IsEnabled && !mirrorItem.Active,"mirror option unavailable when target disappears");
        Check(dock.Parent != status.Parent && Grid.GetRow(dock) == 1 && dock.Background == null && Panel.GetZIndex(dock) > 0 &&
            dock.HorizontalAlignment == HorizontalAlignment.Right, "system actions float inside the pin row without a background hit strip");
        Check(statusButtons.Count(b => b.Visibility != Visibility.Collapsed) == 4 && statusButtons.All(b => b.Content is System.Windows.Shapes.Path), "USB card keeps four visible icon-only actions");
        Check(statusButtons.All(b => b.Width == 32 && b.Height == 32 && b.Style == statusButtons[0].Style &&
            b.Content is System.Windows.Shapes.Path p && p.Width == 18 && p.Height == 18 && p.StrokeThickness == 1.7),
            "all header actions share control sizing, stroke and interaction style");
        card.UpdateTelemetry(sample with { CellularGeneration = 5 });
        var clipboardHeader = statusButtons.Single(b => AutomationProperties.GetAutomationId(b) == "deviceCardClipboard");
        Check(!clipboardHeader.IsEnabled && clipboardHeader.ContextMenu?.Items.Count == 1, "unbound clipboard cannot toggle; advanced entry is present");
        card.UpdateClipboard(true, false, false, null);
        clipboardHeader.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(clipboardClicks == 1, "clipboard header routes one explicit toggle");
        card.UpdateClipboard(true, true, false, null);
        Check(((SolidColorBrush)((System.Windows.Shapes.Path)clipboardHeader.Content).Stroke).Color == Color.FromRgb(0xFF,0x8D,0x3C), "active clipboard has orange stroke");
        var details = Nodes<StackPanel>(card).Single(p => AutomationProperties.GetAutomationId(p) == "deviceCardTelemetry");
        Check(launchers.All(b => ((SolidColorBrush)((System.Windows.Shapes.Path)((StackPanel)(b.Content is Grid layered ? layered.Children[0] : b.Content)).Children[0]).Fill).Color ==
            Color.FromRgb(0xFF,0x8D,0x3C)) &&
            details.HorizontalAlignment == HorizontalAlignment.Right, "orange dock icons and independent right-aligned telemetry");
        Check(details.Children.Count == 2 && details.Children[0] is StackPanel rg &&
            rg.Children.OfType<TextBlock>().Single().Text == "5G" &&
            details.Children[1] is StackPanel bg && bg.Children.OfType<TextBlock>().Single().Text == "53%" &&
            bg.Children.OfType<BatteryLevelGlyph>().Single().FillFraction == .53 &&
            bg.Children.OfType<System.Windows.Shapes.Path>().Count(p => p.Visibility == Visibility.Visible) == 1,
            "RAT and battery charge/fraction are separately grouped");
        var batteryFill = Nodes<BatteryLevelGlyph>(card).Single();
        card.UpdateTelemetry(new DeviceTelemetrySnapshot(0, false, null, null));
        Check(batteryFill.IsKnown && batteryFill.FillFraction == 0 &&
            Nodes<TextBlock>(card).Any(t => t.Text == "0%"), "known zero battery remains distinct from unknown");
        card.UpdateTelemetry(new DeviceTelemetrySnapshot(null, true, null, null));
        Check(!batteryFill.IsKnown && batteryFill.FillFraction == 0 &&
            Nodes<TextBlock>(card).Any(t => t.Text == "\u2014"), "unknown charge does not imply any fill");
        card.UpdateTelemetry(new DeviceTelemetrySnapshot(100, false, null, null));
        Check(batteryFill.IsKnown && batteryFill.FillFraction == 1, "full battery fills the body");
        card.UpdateTelemetry(sample with { CellularGeneration = 5 });
        Check(statusButtons[0].ToolTip is string tip && tip.Contains("\u5DF2\u5F00\u542F"), "verified On state shown on hover");
        card.UpdateClipboard(false, false, false, null);
        Check(statusButtons.Skip(1).All(b => !b.IsEnabled && ToolTipService.GetShowOnDisabled(b)), "unavailable controls still explain on hover");
        foreach (var (state, label) in new[] {
            (CardNotificationState.WaitingForBus, "连接未就绪"), (CardNotificationState.Checking, "查询中"),
            (CardNotificationState.Switching, "切换中"), (CardNotificationState.Off, "已关闭"), (CardNotificationState.AndroidOnly, "仅手机已开"),
            (CardNotificationState.PermissionRequired, "手机权限未就绪"), (CardNotificationState.OutcomeUnknown, "结果未确认"), (CardNotificationState.Error, "状态检查失败") })
        {
            card.Update(selected, 1, null, state);
            var bell = Nodes<Button>(card).Single(b => AutomationProperties.GetAutomationId(b) == "deviceCardNotification");
            Check(AutomationProperties.GetName(bell) == "\u901A\u77E5\u6865 \u00B7 " + label &&
                bell.ToolTip is string hover && hover.Contains("\u53F3\u952E\u6253\u5F00\u9AD8\u7EA7\u83DC\u5355"),
                "accessible state and right-click help: " + state);
            var beforeClick = bridgeClicks;
            bell.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(bridgeClicks == beforeClick + (state == CardNotificationState.Off ? 1 : 0) && advancedClicks == 1,
                "left click never navigates and toggles only verified Off: " + state);
        }
        card.Update(selected, 1, null, CardNotificationState.On, allowNotificationToggle: false);
        var readOnlyBell = Nodes<Button>(card).Single(b => AutomationProperties.GetAutomationId(b) == "deviceCardNotification");
        readOnlyBell.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(bridgeClicks == 1 && advancedClicks == 1, "read-only bell never toggles or navigates");
        card.Update(selected, 1, null, CardNotificationState.On);
        var buttons = Nodes<Button>(card).ToList();
        Check(buttons.Where(b => new[] { "\u606F\u5C4F\u663E\u793A", "网络互补", "屏幕镜像", "文件管理", "添加常用 APP" }.Contains(AutomationProperties.GetName(b)))
            .Count(b => !b.IsEnabled) == 4, "unwired controls disabled");
        buttons.First(b => AutomationProperties.GetName(b) == "应用管理").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        buttons.First(b => AutomationProperties.GetAutomationId(b) == "deviceCardNotification").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(appClicks == 1 && bridgeClicks == 2 && advancedClicks == 1, "app launch and verified On toggle stay separate from settings");
        int filesClicks = 0;
        var withFiles = new DeviceCardView(new ComboBox(), new StackPanel(), null, null, openFiles: () => filesClicks++);
        var files = Nodes<Button>(withFiles).Single(b => AutomationProperties.GetName(b) == "\u6587\u4EF6\u7BA1\u7406");
        files.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(files.IsEnabled && filesClicks == 1, "wired files tile only invokes its page callback");
        Check(CardNotificationAction.DesiredState(CardNotificationState.Off) == true, "verified Off offers explicit enable");
        Check(CardNotificationAction.DesiredState(CardNotificationState.On) == false, "verified On offers explicit disable");
        foreach (var ambiguous in new[] { CardNotificationState.Unavailable, CardNotificationState.WaitingForBus, CardNotificationState.Checking,
            CardNotificationState.Switching, CardNotificationState.AndroidOnly, CardNotificationState.PermissionRequired, CardNotificationState.OutcomeUnknown, CardNotificationState.Error })
            Check(CardNotificationAction.DesiredState(ambiguous) == null, "no implicit toggle for " + ambiguous);
        var current = new CardNotificationTarget(card, 1, Guid.NewGuid(), "serial", "epoch-a", new object());
        Check(current == (current with { }), "same notification lookup stays current");
        Check(current != (current with { SelectionVersion = 2 }), "stale lookup after selection change");
        Check(current != (current with { Epoch = "epoch-b" }), "stale lookup after reconnect with reused transport");
        Check(current != (current with { Connection = new object() }), "stale lookup after authenticated session change");
        card.UpdatePins(new[] { new CardAppTile("org.example.first", "Test app", null, null, "Launch unavailable") }, null);
        Check(Nodes<Button>(card).Any(b => AutomationProperties.GetAutomationId(b) == "deviceCardPin:org.example.first" && !b.IsEnabled), "a saved app does not bypass ordinary launch gate");
        Check(!Nodes<Button>(card).Any(b => AutomationProperties.GetAutomationId(b) == "deviceCardManagePins"), "footer has no separate manage shortcut");
        int removes=0,toggles=0,shortcuts=0; bool? forwardAudio=true;
        card.UpdatePins(new[] { new CardAppTile("org.example.first","Test app",null,()=>{},"Launch",()=>removes++,true,()=>toggles++,()=>shortcuts++,()=>forwardAudio,()=>forwardAudio=!forwardAudio),
            new CardAppTile("org.example.normal","Ordinary app",null,()=>{},"Launch") },
            null,(_,_,_)=>{});
        var tile=Nodes<Button>(card).Single(b=>AutomationProperties.GetAutomationId(b)=="deviceCardPin:org.example.first");
        var actions=tile.ContextMenu.Items.OfType<MenuItem>().ToArray();
        var toggleItem = (AppToggleMenuItem)actions[0];
        var toggleHeader = (DockPanel)toggleItem.Header;
        var checkMark = (TextBlock)toggleHeader.Children[0];
        var stableLabel = (TextBlock)toggleHeader.Children[1];
        Check(DockPanel.GetDock(checkMark)==Dock.Right && checkMark.Visibility==Visibility.Visible &&
            stableLabel.Text=="\u81EA\u9002\u5E94\u6392\u7248", "adaptive item uses fixed label and right-side check");
        toggleItem.SetActive(false);
        Check(checkMark.Visibility==Visibility.Hidden && stableLabel.Text=="\u81EA\u9002\u5E94\u6392\u7248", "off hides check without replacing action label");
        var audio = (AppToggleMenuItem)actions[1];
        Check(audio.Active && audio.IsEnabled && AutomationProperties.GetAutomationId(audio)=="deviceCardAudioForwarding", "home menu shows saved audio state beside adaptive");
        var audioBadge = Nodes<Border>(tile).Single(b=>AutomationProperties.GetAutomationId(b)=="deviceCardAudioBadge");
        Check(audioBadge.Visibility==Visibility.Visible,"enabled app audio displays badge");
        var badgeStack = (StackPanel)audioBadge.Parent;
        var adaptiveBadge = (Border)badgeStack.Children[0];
        badgeStack.Measure(new Size(40,100)); badgeStack.Arrange(new Rect(0,0,40,100));
        Check(badgeStack.Orientation==Orientation.Vertical && badgeStack.HorizontalAlignment==HorizontalAlignment.Right &&
            badgeStack.VerticalAlignment==VerticalAlignment.Top && badgeStack.Children[1]==audioBadge &&
            adaptiveBadge.Width==audioBadge.Width && adaptiveBadge.Height==audioBadge.Height && adaptiveBadge.Margin==audioBadge.Margin &&
            audioBadge.TranslatePoint(new Point(0,0),badgeStack).Y>adaptiveBadge.TranslatePoint(new Point(0,0),badgeStack).Y,
            "both badges share the upper-right vertical column and identical geometry");
        audio.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Check(audioBadge.Visibility==Visibility.Collapsed,"disabled app audio hides badge");
        Check(forwardAudio == false && !audio.Active, "home audio toggle persists through callback and refreshes check");
        forwardAudio = null;
        tile.ContextMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        Check(!audio.IsEnabled && !audio.Active, "unavailable pin target disables home audio setting");
        actions[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        actions[2].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        actions[3].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Check(tile.AllowDrop&&toggles==1&&removes==1&&shortcuts==1,"pin exposes drag and scoped context actions including Windows shortcut");
        var badge=Nodes<Border>(card).Single(b=>AutomationProperties.GetAutomationId(b)=="deviceCardAdaptiveBadge");
        Check(!badge.IsHitTestVisible && badge.HorizontalAlignment==HorizontalAlignment.Right &&
            badge.VerticalAlignment==VerticalAlignment.Top && tile.HorizontalContentAlignment==HorizontalAlignment.Stretch, "only adaptive card has a noninteractive top right badge");
        forwardAudio = true;
        card.UpdatePins(new[] { new CardAppTile("org.example.audioonly","Audio only",null,()=>{},"Launch",
            ReadAudioForwarding:()=>forwardAudio,ToggleAudioForwarding:()=>forwardAudio=!forwardAudio) },null);
        var lone = Nodes<Border>(card).Single(b=>AutomationProperties.GetAutomationId(b)=="deviceCardAudioBadge");
        var loneStack = (StackPanel)lone.Parent;
        loneStack.Measure(new Size(40,100)); loneStack.Arrange(new Rect(0,0,40,100));
        Check(loneStack.Children.Count==1 && lone.Visibility==Visibility.Visible && lone.TranslatePoint(new Point(0,0),loneStack).Y==0,
            "audio badge occupies top position when adaptive is absent");
        card.UpdatePins(Array.Empty<CardAppTile>(), "offline");
        Check(!Nodes<Button>(card).Any(b=>AutomationProperties.GetAutomationId(b).StartsWith("deviceCardPin:",StringComparison.Ordinal)), "offline view drops stale pins");
        CheckPinStore();
        Check(Nodes<Button>(card).Single(b=>AutomationProperties.GetAutomationId(b)=="deviceCardOpenSettings").IsEnabled &&
            !Nodes<Expander>(card).Any(), "phone icon provides the device-settings entry without inline panel");
        card.UpdatePins(Enumerable.Range(1, 8).Select(i => new CardAppTile("org.example.app" + i,
            "示例应用 " + i, null, null, "测试数据：普通版不启动")).ToArray(), null);
        var background = new Border { Background = new SolidColorBrush(Color.FromRgb(24, 24, 24)), Padding = new Thickness(12), Child = card };
        foreach (double width in new[] { 340d, 590d, 920d })
        {
            background.Measure(new Size(width, 880));
            background.Arrange(new Rect(0, 0, width, 650));
            background.UpdateLayout();
            var header = (Grid)status.Parent;
            Check(card.ActualWidth <= width && header.ActualWidth <= card.ActualWidth, $"layout fits {width}px");
            var dockCorner = dock.TranslatePoint(new Point(dock.ActualWidth, dock.ActualHeight), card);
            Check(dockCorner.X > card.ActualWidth - 42 && dockCorner.X <= card.ActualWidth &&
                dockCorner.Y > card.ActualHeight - 52 && dockCorner.Y < card.ActualHeight,
                $"system launchers stay inside the lower-right corner at {width}px");
            Check(Grid.GetRow(status) == (width == 340 ? 1 : 0), $"status strip uses only needed rows at {width}px");
            if (width >= 590)
                Check(status.TranslatePoint(new Point(status.ActualWidth,0),header).X <
                    details.TranslatePoint(new Point(),header).X &&
                    details.TranslatePoint(new Point(details.ActualWidth,0),header).X >= header.ActualWidth - 2,
                    $"controls stay left and readings stay right at {width}px");
            var wrap = Nodes<WrapPanel>(card).Single(x => x.Children.OfType<Button>().Any(b => AutomationProperties.GetAutomationId(b).StartsWith("deviceCardPin:",StringComparison.Ordinal)));
            Check(wrap.Children.OfType<Button>().All(b => b.MinHeight >= 76 &&
                ((StackPanel)(b.Content is Grid layered ? layered.Children[0] : b.Content)).Children[0] is FrameworkElement p && p.Width == 36 && p.Height == 36),
                $"pin icons maintain size at {width}px");
            Check(wrap.Children.Count == 8 && wrap.Children.OfType<Button>().All(b => b.TranslatePoint(new Point(b.ActualWidth, 0), wrap).X <= wrap.ActualWidth + 1),
                $"eight app tiles fit at {width}px");
        }
        var many = Enumerable.Range(1, 48).Select(i => new CardAppTile("org.example.scroll" + i,
            "App " + i, null, null, "", null)).ToArray();
        card.UpdatePins(many, null);
        background.Measure(new Size(590, 340));
        background.Arrange(new Rect(0, 0, 590, 340));
        background.UpdateLayout();
        var scroll = Nodes<ScrollViewer>(card).Single(x => AutomationProperties.GetAutomationId(x) == "deviceCardPinScroll");
        var dockBefore = dock.TranslatePoint(new Point(0,0),card);
        var last = Nodes<Button>(card).Single(b => AutomationProperties.GetAutomationId(b) == "deviceCardPin:org.example.scroll48");
        Check(scroll.ScrollableHeight > 0 && last.TranslatePoint(new Point(),scroll).Y > scroll.ViewportHeight,
            "many pinned shortcuts overflow only in their own scroll region");
        scroll.ScrollToEnd();
        background.UpdateLayout();
        Check(scroll.VerticalOffset > 0 && last.TranslatePoint(new Point(0,last.ActualHeight),scroll).Y <= scroll.ViewportHeight + 2,
            "last pinned app scrolls into view");
        Check(dock.TranslatePoint(new Point(0,0),card) == dockBefore, "scrolling pinned apps does not move the bottom dock");
        if (args.Length == 1)
        {
            card.UpdatePins(new[] { new CardAppTile("org.example.notes", "示例 · 笔记", null, null, "测试数据"),
                new CardAppTile("org.example.files", "示例 · 文件", null, null, "测试数据") }, null);
            background.Measure(new Size(920, 650));
            background.Arrange(new Rect(0, 0, 920, 650));
            background.UpdateLayout();
            var bitmap = new RenderTargetBitmap(920, 650, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(background);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = File.Create(args[0]);
            encoder.Save(output);
        }
        CheckSettingsWindow(application);
        return 0;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    static void CheckSettingsWindow(Application application)
    {
        var owner = new Window { Width = 500, Height = 360, Opacity = 0, ShowInTaskbar = false, ShowActivated = false };
        int styled = 0, ownerClosing = 0, ownerClosed = 0;
        owner.Closing += (_, _) => ownerClosing++;
        owner.Closed += (_, _) => ownerClosed++;
        var card = new DeviceCardView(new ComboBox(), new StackPanel(), null, null, styleSettingsWindow: popup =>
        {
            popup.SourceInitialized += (_, _) => styled++;
        });
        application.MainWindow = owner;
        application.ShutdownMode = ShutdownMode.OnMainWindowClose;
        owner.Content = card;
        owner.Show();
        void Flush() => owner.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
        Flush();
        var phone = Nodes<Button>(card).Single(x => AutomationProperties.GetAutomationId(x) == "deviceCardOpenSettings");
        phone.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Flush();
        var child = owner.OwnedWindows.Cast<Window>().Single();
        var hwnd = new System.Windows.Interop.WindowInteropHelper(child).Handle;
        Check(hwnd != IntPtr.Zero && child.IsVisible && styled == 1, "owned settings window receives the native caption style hook");
        // The native title-bar X sends WM_SYSCOMMAND/SC_CLOSE to this child HWND.
        SendMessage(hwnd, 0x0112, new IntPtr(0xF060), IntPtr.Zero);
        Flush();
        Check(!child.IsVisible && owner.IsVisible && ownerClosing == 0 && ownerClosed == 0 &&
            ReferenceEquals(application.MainWindow, owner) && !owner.Dispatcher.HasShutdownStarted,
            "native child close leaves the owner visible and running");
        phone.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Flush();
        var next = owner.OwnedWindows.Cast<Window>().Single();
        Check(!ReferenceEquals(child, next) && next.IsVisible && styled == 2, "closed settings can reopen with the same content");
        owner.Content = null;
        Flush();
        Check(!next.IsVisible && owner.IsVisible && ownerClosing == 0, "leaving the device card closes only its popup");
        application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        owner.Close();
    }

    static void CheckPinStore()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "device-card-pin-fixture-" + Guid.NewGuid().ToString("N"));
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        var store = new DeviceCardPins(root);
        try
        {
            Check(store.Load(first).Length == 0, "new device has no fake pins");
            Check(store.Pin(first, "org.example.one").Length == 1 && store.Pin(first, "org.example.one").Length == 1, "duplicate pin is ignored");
            store.Pin(first, "org.example.two");
            store.Pin(second, "org.sample.other");
            store.MoveRelative(first, "org.example.two", "org.example.one", false);
            Check(new DeviceCardPins(root).Load(first).SequenceEqual(new[] { "org.example.two", "org.example.one" }), "order persists on reopen");
            Check(new DeviceCardPins(root).Load(second).SequenceEqual(new[] { "org.sample.other" }), "pins isolated by device identity");
            Check(store.Remove(first, "org.example.two").SequenceEqual(new[] { "org.example.one" }), "remove retains other items");
            Check(!store.IsAudioForwardingEnabled(first, "org.example.two") && !store.IsMirrorAudioEnabled(first), "app and mirror audio default off");
            File.WriteAllText(Path.Combine(root, first.ToString("N") + ".muted-apps.json"), "[\"org.example.one\"]");
            Check(!store.ShouldForwardAudio(first,"org.example.one") && !store.ShouldForwardAudio(first,"org.example.two"), "legacy mute list cannot implicitly opt in");
            store.SetAudioForwarding(first, "org.example.two", true);
            var audioReload = new DeviceCardPins(root);
            Check(audioReload.ShouldForwardAudio(first, "org.example.two") &&
                !audioReload.ShouldForwardAudio(first, "org.example.one") &&
                !audioReload.ShouldForwardAudio(second, "org.example.two"), "explicit audio on persists and is isolated");
            audioReload.SetMirrorAudio(first, true);
            Check(new DeviceCardPins(root).IsMirrorAudioEnabled(first) && !audioReload.IsMirrorAudioEnabled(second) &&
                !audioReload.ShouldForwardAudio(first,"wea.desktop.mirror"), "mirror preference independent of app and device");
            audioReload.SetAudioForwarding(first, "org.example.two", false);
            audioReload.SetMirrorAudio(first,false);
            Check(!new DeviceCardPins(root).ShouldForwardAudio(first, "org.example.two") &&
                !new DeviceCardPins(root).IsMirrorAudioEnabled(first), "audio disabled survives reopen");
            store.SetAdaptive(first, "org.example.two", true);
              var restarted = new DeviceCardPins(root);
              Check(restarted.IsAdaptive(first, "org.example.two") && !restarted.IsAdaptive(second, "org.example.two") &&
                  !restarted.IsAdaptive(first, "org.example.one"), "adaptive persists per device and app, independent of pins");
              restarted.SetAdaptive(first, "org.example.two", false);
              Check(!new DeviceCardPins(root).IsAdaptive(first, "org.example.two"), "disabling adaptive survives restart");
              bool rejected = false;
            try { store.Pin(Guid.Empty, "org.example.one"); } catch (ArgumentException) { rejected = true; }
            Check(rejected && !DeviceCardPins.IsPackage("org.example;command"), "identity and package syntax required");
            var more = Enumerable.Range(1, 48).Select(i=>$"org.example.pin{i}").ToArray();
            foreach(var package in more) store.Pin(first,package);
            Check(new DeviceCardPins(root).Load(first).SequenceEqual(new[]{"org.example.one"}.Concat(more)),
                "pins beyond 12 persist in the original insertion order");
            store.MoveRelative(first, more[^1],more[11],false);
            Check(new DeviceCardPins(root).Load(first)[12]==more[^1],"reorder between rows persists above the old cap");
            string invalid = Path.Combine(root, second.ToString("N") + ".json");
            File.WriteAllText(invalid, "{");
            rejected = false;
            try { store.Pin(second, "org.example.one"); } catch (System.Text.Json.JsonException) { rejected = true; }
            Check(rejected && File.ReadAllText(invalid) == "{", "corrupt settings fail closed without overwrite");
        }
        finally
        {
            foreach (var id in new[] { first, second }) File.Delete(Path.Combine(root, id.ToString("N") + ".json"));
            File.Delete(Path.Combine(root, first.ToString("N") + ".adaptive.json"));
            File.Delete(Path.Combine(root, first.ToString("N") + ".muted-apps.json"));
            File.Delete(Path.Combine(root, first.ToString("N") + ".audio-enabled-apps.json"));
            File.Delete(Path.Combine(root, first.ToString("N") + ".mirror-audio.json"));
            if (Directory.Exists(root)) Directory.Delete(root);
        }
    }

    static IEnumerable<T> Nodes<T>(DependencyObject node) where T : DependencyObject
    {
        if (node is T item) yield return item;
        foreach (var child in LogicalTreeHelper.GetChildren(node))
            if (child is DependencyObject d)
                foreach (var result in Nodes<T>(d)) yield return result;
    }
    static void Check(bool condition, string test)
    {
        if (!condition) throw new InvalidOperationException(test);
        Console.WriteLine("PASS " + test);
    }
}
