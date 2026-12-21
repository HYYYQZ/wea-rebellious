using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Documents;
using System.Windows.Media.Imaging;
using System.Runtime.InteropServices;

namespace Wea.App
{
    internal enum CardNotificationState { Unavailable, WaitingForBus, Checking, Switching, Off, On, AndroidOnly, PermissionRequired, OutcomeUnknown, Error }

    internal static class CardNotificationAction
    {
        // Do not invert a fresh device state after the user clicked a stale label.
        internal static bool? DesiredState(CardNotificationState state) => state switch
        {
            CardNotificationState.Off => true,
            CardNotificationState.On => false,
            _ => null
        };
    }

    // An ADB transport name can be reused after reconnect. Stamp the view,
    // selection, authenticated profile, transport epoch and actual session.
    internal sealed record CardNotificationTarget(DeviceCardView Card, long SelectionVersion, Guid DeviceId,
        string Transport, string Epoch, object Connection);

    internal sealed record CardAppTile(string Package, string Label, ImageSource Icon, Action Launch, string Help,
        Action Remove = null, bool Adaptive = false, Action ToggleAdaptive = null, Action SendShortcut = null,
        Func<bool?> ReadAudioForwarding = null, Action ToggleAudioForwarding = null);

    // Presentation only: the card never discovers, binds, or operates a device.
    internal sealed class AppToggleMenuItem : MenuItem
    {
        readonly string label;
        readonly TextBlock mark = new() { Text = "\u2713", Margin = new Thickness(12, 0, 0, 0) };
        internal bool Active { get; private set; }

        internal AppToggleMenuItem(string label)
        {
            this.label = label;
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            var header = new DockPanel { MinWidth = 170, LastChildFill = true };
            DockPanel.SetDock(mark, Dock.Right);
            header.Children.Add(mark);
            header.Children.Add(new TextBlock { Text = label });
            Header = header;
            SetActive(false);
        }

        internal void SetActive(bool active)
        {
            Active = active;
            mark.Visibility = active ? Visibility.Visible : Visibility.Hidden;
            AutomationProperties.SetName(this, label + (active ? "\uFF0C\u5DF2\u5F00\u542F" : "\uFF0C\u5DF2\u5173\u95ED"));
        }
    }

    internal sealed class DeviceCardView : Border
    {
        static readonly Brush Surface = Color("#262626"), Tile = Color("#343434"), Line = Color("#484848");
        static readonly Brush TextColor = Color("#F3F3F3"), Muted = Color("#BBBBBB");
        static readonly Brush Accent = Color("#FF8D3C"), Online = Color("#64DCAF");
        static readonly Brush ActionHover = Color("#403933"), ActionPressed = Color("#4E3B2D");
        static readonly Style StatusActionStyle = CreateStatusActionStyle();
        static readonly Style HeaderQuickActionStyle = CreateStatusActionStyle(Color("#302D2B"), false);
        static readonly Style LauncherStyle = CreateStatusActionStyle(Color("#382F2A"));
        readonly TextBlock identity = Label("尚未选择设备", 18, TextColor, true);
        readonly TextBlock connection = Label("正在检查 ADB…", 13, Muted);
        readonly TextBlock health = Label("设备服务：未核验", 13, Muted);
        readonly System.Windows.Shapes.Path notificationGlyph;
        readonly Button notification, mirror, moon, clipboard, wirelessDisconnect;
        readonly Func<bool?> readMirrorAudio;
        readonly Border mirrorAudioBadge;
        readonly AppToggleMenuItem mirrorAudioItem;
        readonly StackPanel setupPanel;
        Window deviceSettingsWindow;
        bool revealSettingsWhenLoaded;
        const string PinDragFormat = "WEA.DeviceCardPin";
        string activePinDrag;
        PinDragAdorner pinDragAdorner;

        sealed class PinDragAdorner : Adorner
        {
            readonly ImageSource snapshot;
            readonly Size size;
            Point location;
            Rect? marker;
            internal PinDragAdorner(UIElement target, ImageSource snapshot, Size size) : base(target)
            {
                this.snapshot = snapshot;
                this.size = size;
                IsHitTestVisible = false;
            }

            internal void FollowPointer()
            {
                if (!GetCursorPos(out var screen) || PresentationSource.FromVisual(AdornedElement) == null) return;
                location = AdornedElement.PointFromScreen(new Point(screen.X,screen.Y));
                InvalidateVisual();
            }

            internal void Mark(Rect? slot)
            {
                if (marker == slot) return;
                marker = slot;
                InvalidateVisual();
            }

            protected override void OnRender(DrawingContext dc)
            {
                if (marker is Rect slot) dc.DrawRoundedRectangle(Accent,null,slot,1.5,1.5);
                var at = new Rect(new Point(location.X+10,location.Y+8),size);
                var shadow = at;
                shadow.Offset(1,3);
                dc.PushOpacity(.82);
                dc.DrawRoundedRectangle(Brushes.Black,null,shadow,6,6);
                dc.DrawImage(snapshot,at);
                dc.Pop();
            }

            [StructLayout(LayoutKind.Sequential)] struct CursorPoint { public int X, Y; }
            [DllImport("user32.dll")] static extern bool GetCursorPos(out CursorPoint point);
        }
        static Image PinImage(ImageSource source)
        {
            var image = new Image { Source = source, Width = 36, Height = 36, Stretch = Stretch.Uniform,
                UseLayoutRounding = true, SnapsToDevicePixels = true };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            return image;
        }
        readonly WrapPanel pins = new() { Margin = new Thickness(0, 8, 0, 0) };
        readonly TextBlock pinsHint = Label("连接并确认设备后可管理常用 APP。", 11, Muted);

        bool canToggleNotifications;
        readonly Action<Window> styleSettingsWindow;

        internal DeviceCardView(FrameworkElement picker, FrameworkElement settings, Action openApps, Action toggleNotifications, Action openMirror = null, Action toggleScreenOff = null, Action openFiles = null, Action openNotificationSettings = null, Action<Window> styleSettingsWindow = null, Action toggleClipboard = null, Action openClipboardSettings = null, Action disconnectWireless = null, Func<bool?> readMirrorAudio = null, Action toggleMirrorAudio = null)
        {
            this.styleSettingsWindow = styleSettingsWindow;
            this.readMirrorAudio = readMirrorAudio;
            Background = Surface;
            CornerRadius = new CornerRadius(18);
            Padding = new Thickness(16, 16, 16, 12);
            Margin = new Thickness(0, 10, 0, 0);

            var layout = new Grid();
            Child = layout;
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var stack = new StackPanel();
            layout.Children.Add(stack);
            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var device = new DockPanel { MaxWidth = 100, HorizontalAlignment = HorizontalAlignment.Left };
            var phone = StatusButton("phone", "设备设置", "查看连接详情、配对和通知桥接", RevealSettings, Accent);
            phone.Content = Glyph("phone", Accent, 26);
            phone.Margin = new Thickness(0, 0, 4, 0);
            AutomationProperties.SetAutomationId(phone, "deviceCardOpenSettings");
            DockPanel.SetDock(phone, Dock.Left);
            device.Children.Add(phone);
            var title = new StackPanel();
            identity.TextWrapping = TextWrapping.NoWrap;
            identity.TextTrimming = TextTrimming.CharacterEllipsis;
            title.Children.Add(identity);
            title.Children.Add(connection);
            device.Children.Add(title);
            header.Children.Add(device);

            var system = new StackPanel { Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 12, 3) };
            AutomationProperties.SetAutomationId(system, "deviceCardSystemDock");
            system.Children.Add(SystemLauncher("apps", "\u5E94\u7528\u7BA1\u7406", "\u6253\u5F00\u5E94\u7528\u7BA1\u7406", openApps));
            mirror = SystemLauncher("mirror", "\u5C4F\u5E55\u955C\u50CF", "\u8BF7\u5148\u8FDE\u63A5\u5DF2\u914D\u5BF9\u624B\u673A", openMirror);
            AutomationProperties.SetAutomationId(mirror, "deviceCardMirror");
            mirror.IsEnabled = false;
            var mirrorContent = (StackPanel)mirror.Content;
            mirror.Content = null;
            mirror.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            mirrorContent.HorizontalAlignment = HorizontalAlignment.Center;
            var mirrorLayers = new Grid();
            mirrorLayers.Children.Add(mirrorContent);
            mirrorAudioBadge = AudioBadge("deviceCardMirrorAudioBadge");
            mirrorLayers.Children.Add(mirrorAudioBadge);
            mirror.Content = mirrorLayers;
            if (readMirrorAudio != null && toggleMirrorAudio != null)
            {
                mirrorAudioItem = new AppToggleMenuItem("音频转发") { ToolTip = "重开窗口后生效" };
                AutomationProperties.SetAutomationId(mirrorAudioItem, "deviceCardMirrorAudioForwarding");
                mirror.ContextMenu = new ContextMenu();
                mirror.ContextMenu.Items.Add(mirrorAudioItem);
                mirror.ContextMenu.Opened += (_, _) => RefreshMirrorAudio();
                mirrorAudioItem.Click += (_, _) => { toggleMirrorAudio(); RefreshMirrorAudio(); };
            }
            system.Children.Add(mirror);
            system.Children.Add(SystemLauncher("folder", "\u6587\u4EF6\u7BA1\u7406", "\u67E5\u770B\u6587\u4EF6\u7BA1\u7406\u9875\u9762", openFiles));
            Grid.SetRow(system, 1);
            Panel.SetZIndex(system, 2);
            layout.Children.Add(system);

            var telemetry = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(8, 0, 0, 0) };
            AutomationProperties.SetAutomationId(telemetry, "deviceCardTelemetry");
            Grid.SetColumnSpan(telemetry, 3);
            Grid.SetRow(telemetry, 1);
            header.Children.Add(telemetry);
            var radioGroup = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            cellularGlyph = new SignalLevelGlyph(false, 15, TextColor, Muted);
            radioGroup.Children.Add(cellularGlyph);
            cellularBadge = Label("", 10, TextColor, true);
            cellularBadge.Visibility = Visibility.Collapsed;
            cellularBadge.Margin = new Thickness(2, 0, 0, 0);
            radioGroup.Children.Add(cellularBadge);
            wifiGlyph = new SignalLevelGlyph(true, 15, TextColor, Muted) { Margin = new Thickness(7, 0, 0, 0) };
            radioGroup.Children.Add(wifiGlyph);
            telemetry.Children.Add(radioGroup);
            var batteryGroup = new StackPanel { Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
            batteryGlyph = new BatteryLevelGlyph(TextColor, Muted, Online);
            batteryGroup.Children.Add(batteryGlyph);
            batteryValue = Label("\u2014", 11, TextColor, true);
            batteryValue.Margin = new Thickness(4, 0, 0, 0);
            batteryGroup.Children.Add(batteryValue);
            chargingGlyph = AddTelemetry(batteryGroup, "charging", "\u6B63\u5728\u5145\u7535", 3, 12);
            telemetry.Children.Add(batteryGroup);
            var status = new StackPanel { Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
            AutomationProperties.SetAutomationId(status, "deviceCardStatus");
            notification = StatusButton("bell", "\u901A\u77E5\u6865", "\u901A\u77E5\u6865",
                toggleNotifications == null && openNotificationSettings == null ? null : () =>
                {
                    if (canToggleNotifications) toggleNotifications?.Invoke();
                });
            AutomationProperties.SetAutomationId(notification, "deviceCardNotification");
            if (openNotificationSettings != null)
            {
                var menu = new ContextMenu();
                var advanced = new MenuItem { Header = "\u9AD8\u7EA7\u9009\u9879" };
                AutomationProperties.SetAutomationId(advanced, "deviceCardNotificationAdvanced");
                advanced.Click += (_, _) => openNotificationSettings();
                menu.Items.Add(advanced);
                notification.ContextMenu = menu;
            }
            notificationGlyph = (System.Windows.Shapes.Path)notification.Content;
            status.Children.Add(notification);
            moon=StatusButton("moon", "\u606F\u5C4F\u663E\u793A", "\u5148\u6253\u5F00\u8BE5\u624B\u673A\u7684\u955C\u50CF\u6216\u72EC\u7ACB APP", toggleScreenOff);
            moon.IsEnabled=false;
            status.Children.Add(moon);
            status.Children.Add(StatusButton("network", "\u7F51\u7EDC\u4E92\u8865", "\u7F51\u7EDC\u4E92\u8865\uFF1A\u5F53\u524D\u672A\u63A5\u5165", null));
            clipboard = StatusButton("clipboard", "剪贴板", "电脑到当前手机", toggleClipboard);
            AutomationProperties.SetAutomationId(clipboard, "deviceCardClipboard");
            if (openClipboardSettings != null)
            {
                var menu = new ContextMenu();
                var item = new MenuItem { Header = "剪贴板设置" };
                item.Click += (_, _) => openClipboardSettings();
                menu.Items.Add(item);
                clipboard.ContextMenu = menu;
            }
            clipboard.IsEnabled = false;
            status.Children.Add(clipboard);
            wirelessDisconnect=StatusButton("disconnect", "断开无线 ADB", "断开无线 ADB，不会自动重连", disconnectWireless, Accent);
            AutomationProperties.SetAutomationId(wirelessDisconnect, "deviceCardWirelessDisconnect");
            wirelessDisconnect.Visibility=Visibility.Collapsed;
            status.Children.Add(wirelessDisconnect);
            foreach (Button button in status.Children)
            {
                button.Style = HeaderQuickActionStyle;
                button.Margin = new Thickness(0, 0, 5, 0);
            }

            UpdateTelemetry(null);
            header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(status, 1);
            Grid.SetColumnSpan(status, 3);
            header.Children.Add(status);
            header.SizeChanged += (_, e) =>
            {
                bool wrapStatus = e.NewSize.Width < 480;
                Grid.SetColumn(status, wrapStatus ? 0 : 1);
                Grid.SetColumnSpan(status, wrapStatus ? 3 : 1);
                Grid.SetColumn(telemetry, wrapStatus ? 0 : 2);
                Grid.SetColumnSpan(telemetry, wrapStatus ? 3 : 1);
                Grid.SetRow(telemetry, wrapStatus ? 1 : 0);
                device.MaxWidth = Math.Min(210, e.NewSize.Width);
                Grid.SetRow(status, wrapStatus ? 1 : 0);
                status.Margin = wrapStatus ? new Thickness(0, 6, 0, 0) : new Thickness(8, 0, 0, 0);
            };
            stack.Children.Add(header);
            stack.Children.Add(Divider());



            stack.Children.Add(Label("常用 APP", 16, TextColor, true));
            UpdatePins(Array.Empty<CardAppTile>(), "连接并确认设备后可管理常用 APP。");
            pins.SizeChanged += (_, e) =>
            {
                if (e.NewSize.Width <= 0) return;
                // Equal columns at a comfortable target size, including a
                // narrow fallback, without rebuilding the pin controls.
                int columns = Math.Max(1, (int)(e.NewSize.Width / 106));
                double width = Math.Min(124, Math.Floor(e.NewSize.Width / columns));
                if (pins.ItemWidth != width) pins.ItemWidth = width;
            };
            // Leave scrollable clearance for the bottom-right dock and the shell logo.
            var pinRows = new StackPanel { Margin = new Thickness(0, 0, 0, 104) };
            pinRows.Children.Add(pins);
            pinRows.Children.Add(pinsHint);
            var scroll = new ScrollViewer
            {
                Content = pinRows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Focusable = false
            };
            AutomationProperties.SetAutomationId(scroll, "deviceCardPinScroll");
            Grid.SetRow(scroll, 1);
            layout.Children.Add(scroll);

            setupPanel = new StackPanel { Margin = new Thickness(18) };
            setupPanel.Children.Add(Label("ADB 连接与配对", 18, TextColor, true));
            health.Margin = new Thickness(0, 8, 0, 5);
            setupPanel.Children.Add(health);
            setupPanel.Children.Add(picker);
            setupPanel.Children.Add(settings);
            Unloaded += (_, _) => { revealSettingsWhenLoaded = false; CloseDeviceSettings(); };
            IsVisibleChanged += (_, _) => { if (!IsVisible) CloseDeviceSettings(); };
            Loaded += (_, _) =>
            {
                if (!revealSettingsWhenLoaded) return;
                revealSettingsWhenLoaded = false;
                RevealSettings();
            };
        }

        internal void UpdatePins(IReadOnlyList<CardAppTile> apps, string hint, Action<string,string,bool> move = null)
        {
            pins.Children.Clear();
            foreach (var app in apps)
            {
                var tile = ActionTile("apps", app.Label, app.Help, app.Launch);
                tile.MinHeight = 76;
                tile.Margin = new Thickness(0, 0, 7, 7);
                tile.Padding = new Thickness(7, 8, 7, 8);
                var content = (StackPanel)tile.Content;
                var caption = (TextBlock)content.Children[1];
                caption.TextTrimming = TextTrimming.CharacterEllipsis;
                caption.TextWrapping = TextWrapping.NoWrap;
                caption.MaxWidth = 96;
                content.Children.RemoveAt(0);
                content.Children.Insert(0, app.Icon == null ? Glyph("apps", Accent, 36) :
                    PinImage(app.Icon));
                AutomationProperties.SetAutomationId(tile, "deviceCardPin:" + app.Package);
                var audioBadge = AudioBadge("deviceCardAudioBadge");
                var layeredContent = new Grid();
                tile.Content = null;
                tile.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                content.HorizontalAlignment = HorizontalAlignment.Center;
                layeredContent.Children.Add(content);
                var badges = new StackPanel { Orientation = Orientation.Vertical, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false };
                layeredContent.Children.Add(badges);
                tile.Content = layeredContent;
                if (app.Adaptive)
                {
                    var badge = StatusBadge("adaptive", "deviceCardAdaptiveBadge", "\u5DF2\u542F\u7528\u81EA\u9002\u5E94\u6392\u7248", Visibility.Visible);
                    badges.Children.Add(badge);
                    const string adaptiveHint = "\u5DF2\u542F\u7528\u81EA\u9002\u5E94\u6392\u7248";
                    var hintText = string.IsNullOrEmpty(app.Help) ? adaptiveHint : app.Help + "\n" + adaptiveHint;
                    tile.ToolTip = hintText;
                    AutomationProperties.SetHelpText(tile, hintText);
                }
                badges.Children.Add(audioBadge);
                if (app.Remove != null || app.ToggleAdaptive != null || app.SendShortcut != null || app.ToggleAudioForwarding != null)
                {
                    var context = new ContextMenu();
                    if (app.ToggleAdaptive != null)
                    {
                        var adaptive = new AppToggleMenuItem("\u81EA\u9002\u5E94\u6392\u7248");
                        adaptive.SetActive(app.Adaptive);
                        adaptive.Click += (_, _) => app.ToggleAdaptive();
                        context.Items.Add(adaptive);
                    }
                    if (app.ReadAudioForwarding != null && app.ToggleAudioForwarding != null)
                    {
                        var audio = new AppToggleMenuItem("\u97F3\u9891\u8F6C\u53D1");
                        AutomationProperties.SetAutomationId(audio, "deviceCardAudioForwarding");
                        audio.ToolTip = "\u91CD\u5F00\u7A97\u53E3\u540E\u751F\u6548";
                        void RefreshAudio()
                        {
                            var enabled = app.ReadAudioForwarding();
                            audio.SetActive(enabled == true);
                            audio.IsEnabled = enabled.HasValue;
                            audioBadge.Visibility = enabled == true ? Visibility.Visible : Visibility.Collapsed;
                        }
                        context.Opened += (_, _) => RefreshAudio();
                        audio.Click += (_, _) => { app.ToggleAudioForwarding(); RefreshAudio(); };
                        RefreshAudio();
                        context.Items.Add(audio);
                    }
                    if (app.SendShortcut != null)
                    {
                        var shortcut = new MenuItem { Header = "\u53D1\u9001\u5FEB\u6377\u65B9\u5F0F\u5230 Windows\u2026" };
                        AutomationProperties.SetAutomationId(shortcut, "deviceCardSendWindowsShortcut");
                        shortcut.Click += (_, _) => app.SendShortcut();
                        context.Items.Add(shortcut);
                    }
                    if (app.Remove != null)
                    {
                        var remove = new MenuItem { Header = "\u4ECE\u4E3B\u5C4F\u79FB\u9664" };
                        remove.Click += (_, _) => app.Remove();
                        context.Items.Add(remove);
                    }
                    tile.ContextMenu = context;
                }
                if (move != null) MakePinDraggable(tile, app.Package, move);
                pins.Children.Add(tile);
            }
            pinsHint.Text = hint ?? String.Empty;
            pinsHint.Visibility = String.IsNullOrEmpty(hint) ? Visibility.Collapsed : Visibility.Visible;
        }

        void MakePinDraggable(Button tile, string package, Action<string,string,bool> move)
        {
            Point? start = null;
            bool swallowedRelease = false;
            tile.AllowDrop = true;
            tile.PreviewMouseLeftButtonDown += (_, e) => { start = e.GetPosition(this); swallowedRelease = false; };
            tile.PreviewMouseLeftButtonUp += (_, e) =>
            {
                start = null;
                if (swallowedRelease) { swallowedRelease = false; e.Handled = true; }
            };
            tile.PreviewMouseMove += (_, e) =>
            {
                if (start is not Point origin || e.LeftButton != System.Windows.Input.MouseButtonState.Pressed ||
                    activePinDrag != null) return;
                var distance = e.GetPosition(this) - origin;
                if (Math.Abs(distance.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(distance.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                start = null;
                swallowedRelease = true;
                e.Handled = true;
                activePinDrag = package;
                var layer = AdornerLayer.GetAdornerLayer(this);
                var adorner = layer != null ? MakePinDragGhost(tile) : null;
                System.Windows.GiveFeedbackEventHandler feedback = (_, _) => adorner?.FollowPointer();
                try
                {
                    if (adorner != null)
                    {
                        layer.Add(adorner);
                        pinDragAdorner = adorner;
                        tile.GiveFeedback += feedback;
                        adorner.FollowPointer();
                    }
                    DragDrop.DoDragDrop(tile,new DataObject(PinDragFormat,package),DragDropEffects.Move);
                }
                finally
                {
                    tile.GiveFeedback -= feedback;
                    if (adorner != null) layer.Remove(adorner);
                    pinDragAdorner = null;
                    activePinDrag = null;
                    tile.ReleaseMouseCapture();
                }
            };
            bool HasLocalDrag(DragEventArgs e) => activePinDrag != null && activePinDrag != package &&
                e.Data.GetDataPresent(PinDragFormat,false) &&
                StringComparer.Ordinal.Equals(e.Data.GetData(PinDragFormat,false) as string,activePinDrag);
            tile.DragOver += (_, e) =>
            {
                bool valid=HasLocalDrag(e);
                e.Effects=valid?DragDropEffects.Move:DragDropEffects.None; e.Handled=true;
                if (pinDragAdorner == null) return;
                pinDragAdorner.FollowPointer();
                var edge=tile.TranslatePoint(new Point(e.GetPosition(tile).X>=tile.ActualWidth/2 ? tile.ActualWidth : 0,4),this);
                pinDragAdorner.Mark(valid?new Rect(edge.X-2,edge.Y,3,Math.Max(0,tile.ActualHeight-8)):null);
            };
            tile.DragLeave += (_, _) => pinDragAdorner?.Mark(null);
            tile.Drop += (_, e) =>
            {
                if (!HasLocalDrag(e)) return;
                e.Handled=true; e.Effects=DragDropEffects.Move;
                move(activePinDrag,package,e.GetPosition(tile).X>=tile.ActualWidth/2);
            };
        }

        PinDragAdorner MakePinDragGhost(Button tile)
        {
            int width=(int)Math.Ceiling(tile.ActualWidth),height=(int)Math.Ceiling(tile.ActualHeight);
            if (width is <1 or >300 || height is <1 or >300) return null;
            try
            {
                var image=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
                var visual=new DrawingVisual();
                using (var context=visual.RenderOpen())
                    context.DrawRectangle(new VisualBrush(tile){Stretch=Stretch.Fill},null,new Rect(0,0,width,height));
                image.Render(visual);
                image.Freeze();
                return new PinDragAdorner(this,image,new Size(width,height));
            }
            catch (InvalidOperationException) { return null; }
        }

        internal void UpdateScreenOff(bool automatic,bool active,bool enabled,bool busy,string note)
        {
            moon.IsEnabled=enabled;
            if(moon.Content is System.Windows.Shapes.Path glyph)glyph.Stroke=automatic?Accent:Muted;
            var hint=note??(active?"\u53D6\u6D88\u606F\u5C4F\u663E\u793A":
                enabled?(automatic?"\u81EA\u52A8\u606F\u5C4F\u5DF2\u5F00\u542F\uFF0C\u6253\u5F00\u7A97\u53E3\u540E\u751F\u6548\uFF0C\u70B9\u51FB\u5173\u95ED":"\u70B9\u51FB\u5F00\u542F\u81EA\u52A8\u606F\u5C4F"):
                "\u5148\u6253\u5F00\u8BE5\u624B\u673A\u7684\u955C\u50CF\u6216\u72EC\u7ACB APP");
            moon.ToolTip=busy?"\u6B63\u5728\u5207\u6362\u606F\u5C4F\u663E\u793A":hint;
            AutomationProperties.SetHelpText(moon,(string)moon.ToolTip);
        }

        static Border AudioBadge(string automationId) => StatusBadge("audio", automationId, "\u5DF2\u5F00\u542F\u97F3\u9891\u8F6C\u53D1", Visibility.Collapsed);

        static Border StatusBadge(string glyph,string automationId,string name,Visibility visibility)
        {
            var badge = new Border
            {
                Width = 18, Height = 18, CornerRadius = new CornerRadius(4),
                Background = Color("#51392A"), Child = Glyph(glyph, Accent, 12),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 0, 1, 2), IsHitTestVisible = false, Visibility = visibility
            };
            AutomationProperties.SetAutomationId(badge, automationId);
            AutomationProperties.SetName(badge, name);
            return badge;
        }

        void RefreshMirrorAudio()
        {
            var enabled = readMirrorAudio?.Invoke();
            mirrorAudioBadge.Visibility = enabled == true ? Visibility.Visible : Visibility.Collapsed;
            if (mirrorAudioItem != null)
            {
                mirrorAudioItem.SetActive(enabled == true);
                mirrorAudioItem.IsEnabled = enabled.HasValue && mirror.IsEnabled;
            }
        }

        internal void UpdateMirror(bool enabled)
        {
            mirror.IsEnabled = enabled;
            RefreshMirrorAudio();
            mirror.ToolTip = enabled ? "\u5728 Windows \u7A97\u53E3\u955C\u50CF\u624B\u673A\u4E3B\u5C4F\u5E55\uFF0C\u652F\u6301\u9F20\u6807\u548C\u952E\u76D8" : "\u8BF7\u5148\u8FDE\u63A5\u5DF2\u914D\u5BF9\u624B\u673A\uFF0C\u6216\u7B49\u5F85\u955C\u50CF\u542F\u52A8";
            AutomationProperties.SetHelpText(mirror, (string)mirror.ToolTip);
        }

        void CloseDeviceSettings()
        {
            var popup = deviceSettingsWindow;
            deviceSettingsWindow = null;
            popup?.Close();
        }

        internal void RevealSettings()
        {
            if (!IsLoaded) { revealSettingsWhenLoaded = true; return; }
            var owner = Window.GetWindow(this);
            if (owner == null || !owner.IsVisible || !IsVisible) return;
            if (deviceSettingsWindow != null)
            {
                deviceSettingsWindow.Activate();
                return;
            }
            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = setupPanel };
            var popup = new Window
            {
                Title = "设备设置", Owner = owner, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Width = 560, MinWidth = 390, SizeToContent = SizeToContent.Height,
                MaxHeight = Math.Min(680, SystemParameters.WorkArea.Height),
                Background = Surface, Foreground = TextColor, FontFamily = owner.FontFamily,
                Content = scroll, Opacity = owner.Opacity, ShowActivated = owner.ShowActivated
            };
            popup.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Escape) { e.Handled = true; popup.Close(); }
            };
            popup.Closing += (_, _) =>
            {
                if (ReferenceEquals(deviceSettingsWindow, popup)) deviceSettingsWindow = null;
            };
            popup.Closed += (_, _) => scroll.Content = null;
            styleSettingsWindow?.Invoke(popup);
            deviceSettingsWindow = popup;
            popup.Show();
        }

        internal void Update(Wea.Core.AdbDevice selected, int onlineCount, string feedback, CardNotificationState bridgeState, bool allowNotificationToggle = true, string rememberedName = null, string rememberedConnection = null)
        {
            identity.Text = selected == null && rememberedName != null ? rememberedName : selected == null ? (onlineCount == 0 ? "未发现在线设备" : "请选择设备") :
                (String.IsNullOrWhiteSpace(selected.Model) ? "Android 设备" : selected.Model.Replace('_', ' '));
            connection.Text = selected == null && rememberedConnection != null ? rememberedConnection : selected == null ? (onlineCount == 0 ? "连接手机并授权 ADB" : "从列表选择操作目标") : "● 已连接 · ADB";
            connection.Foreground = selected == null ? Muted : Online;
            health.Text = feedback ?? "设备服务：未核验";
            if (selected == null) bridgeState = CardNotificationState.Unavailable;
            string stateText = bridgeState switch
            {
                CardNotificationState.Unavailable => "不可用",
                CardNotificationState.WaitingForBus => "连接未就绪",
                CardNotificationState.Checking => "查询中",
                CardNotificationState.Switching => "切换中",
                CardNotificationState.Off => "已关闭",
                CardNotificationState.On => "已开启",
                CardNotificationState.AndroidOnly => "仅手机已开",
                CardNotificationState.PermissionRequired => "手机权限未就绪",
                CardNotificationState.OutcomeUnknown => "结果未确认",
                _ => "状态检查失败"
            };
            notificationGlyph.Stroke = bridgeState == CardNotificationState.On ? Accent : Muted;
            bool? desired = allowNotificationToggle ? CardNotificationAction.DesiredState(bridgeState) : null;
            canToggleNotifications = desired.HasValue;
            string action = desired switch
            {
                true => " \u00B7 \u5355\u51FB\u5F00\u542F\u901A\u77E5\u8F6C\u53D1",
                false => " \u00B7 \u5355\u51FB\u5173\u95ED\u901A\u77E5\u8F6C\u53D1",
                _ => ""
            };
            string label = "\u901A\u77E5\u6865 \u00B7 " + stateText;
            var tip = label + action;
            if (notification.ContextMenu != null) tip += "\n\u53F3\u952E\u6253\u5F00\u9AD8\u7EA7\u83DC\u5355";
            AutomationProperties.SetName(notification, label);
            notification.ToolTip = tip;
            AutomationProperties.SetHelpText(notification, tip);
        }

        internal void UpdateWirelessDisconnect(bool wireless, bool busy)
        {
            wirelessDisconnect.Visibility = wireless ? Visibility.Visible : Visibility.Collapsed;
            wirelessDisconnect.IsEnabled = wireless && !busy;
            if (wireless) connection.Text = "● 已连接 · 无线 ADB";
        }

        internal void UpdateClipboard(bool available, bool active, bool busy, string feedback)
        {
            clipboard.IsEnabled = available;
            var path = (System.Windows.Shapes.Path)clipboard.Content;
            path.Stroke = active ? Accent : Color("#858585");
            var name = active ? "剪贴板 · 自动发送已开启" : busy ? "剪贴板 · 正在核对" : "剪贴板 · 自动发送关闭";
            var tip = feedback ?? (active ? "\u70B9\u51FB\u5173\u95ED\uFF0C\u4E0D\u518D\u81EA\u52A8\u6062\u590D\u3002"
                : busy ? "\u6B63\u5728\u786E\u8BA4\u5F53\u524D\u624B\u673A\u3002"
                : available ? "\u70B9\u51FB\u5F00\u542F\u5E76\u8BB0\u4F4F\u8FD9\u53F0\u624B\u673A\uFF1B\u91CD\u8FDE\u540E\u4F1A\u81EA\u52A8\u53D1\u9001\u65B0\u526A\u8D34\u677F\u5185\u5BB9\u3002"
                : "\u8BBE\u5907\u5C1A\u672A\u8BA4\u8BC1\u8FDE\u63A5\u3002");
            // Action guidance is kept even if a previous send updated the first line.
            if (active && feedback != null) tip += " 单击关闭。";
            if (clipboard.ContextMenu != null) tip += "\n右键打开剪贴板设置";
            clipboard.ToolTip = tip;
            AutomationProperties.SetName(clipboard, name);
            AutomationProperties.SetHelpText(clipboard, tip);
        }


        static Brush Color(string value) => (Brush)new BrushConverter().ConvertFromString(value);
        static TextBlock Label(string text, double size, Brush color, bool strong = false) =>
            new() { Text = text, FontSize = size, Foreground = color, TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center, FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal };
        // Small line icons keep the card close to the reference without relying on
        // a specific version of the system icon font.
        static System.Windows.Shapes.Path Glyph(string symbol, Brush color, double size = 20)
        {
            string svg = symbol switch
            {
                "disconnect" => "M4,12 L8,8 Q10,6 12,8 M12,16 Q14,18 16,16 L20,12 M4,20 L20,4",
                "phone" => "M7,3 H17 V21 H7 Z M11,18 H13",
                "charging" => "M13,3 L6,13 H11 L10,21 L18,11 H13 Z",
                "bell" => "M4,17 H20 L18,14 V9 A6,6 0 0 0 6,9 V14 Z M9.5,20 Q12,23 14.5,20",
                "moon" => "M9,18 H15 M10,21 H14 M8,15 C8,13 5.5,12.1 5.5,9.2 A6.5,6.5 0 0 1 18.5,9.2 C18.5,12.1 16,13 16,15 Z",
                "network" => "M4,5 H20 A1.5,1.5 0 0 1 21.5,6.5 V15 A1.5,1.5 0 0 1 20,16.5 H16 L14,19 H10 L8,16.5 H4 A1.5,1.5 0 0 1 2.5,15 V6.5 A1.5,1.5 0 0 1 4,5 Z M8,8 V11 M12,8 V11 M16,8 V11",
                "clipboard" => "M9,5 H6 A2,2 0 0 0 4,7 V19 A2,2 0 0 0 6,21 H18 A2,2 0 0 0 20,19 V7 A2,2 0 0 0 18,5 H15 M9,3 H15 V7 H9 Z M8,12 H16 M8,16 H14",
                "apps" => "M4,4 H20 V20 H4 Z M4,12 H20 M12,4 V20",
                "mirror" => "M2,4 H18 V14 H2 Z M6,18 H12 M10,14 V18 M16,10 H22 V21 H16 Z",
                "folder" => "M2,6 H9 L11,9 H22 V20 H2 Z M2,12 H22",
                "audio" => "M3,9 H7 L12,5 V19 L7,15 H3 Z M16,8 Q20,12 16,16 M19,5 Q25,12 19,19",
                "adaptive" => "M5,19 L10,14 M5,14 V19 H10 M14,10 L19,5 M14,5 H19 V10",
                "add" => "M5,12 H19 M12,5 V19",
                _ => throw new ArgumentOutOfRangeException(nameof(symbol))
            };
            return new System.Windows.Shapes.Path { Data = Geometry.Parse(svg), Stroke = color, StrokeThickness = 1.7,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
                Width = size, Height = size, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center };
        }
        static Border Divider() => new() { Height = 1, Background = Line, Margin = new Thickness(0, 12, 0, 12) };
        readonly SignalLevelGlyph cellularGlyph, wifiGlyph;
        readonly BatteryLevelGlyph batteryGlyph;
        readonly System.Windows.Shapes.Path chargingGlyph;
        readonly TextBlock batteryValue, cellularBadge;

        internal void UpdateTelemetry(DeviceTelemetrySnapshot snapshot)
        {
            int? cellular = snapshot?.CellularLevel, wifi = snapshot?.WifiDbm, battery = snapshot?.BatteryPercent;
            string cellLabel = cellular.HasValue ? $"\u79FB\u52A8\u4FE1\u53F7\uFF1A{cellular}/4" : "\u79FB\u52A8\u4FE1\u53F7\uFF1A" + DeviceTelemetry.DescribeUnknown(snapshot?.CellularState);
            string wifiLabel = wifi.HasValue ? $"Wi-Fi\uFF1A{wifi} dBm" : "Wi-Fi\uFF1A" + DeviceTelemetry.DescribeUnknown(snapshot?.WifiState);
            string batteryLabel = battery.HasValue ? $"\u7535\u91CF\uFF1A{battery}%" : "\u7535\u91CF\uFF1A\u672A\u77E5";
            if (snapshot?.Charging == true) batteryLabel += "\uFF0C\u6B63\u5728\u5145\u7535";
            cellularBadge.Text = DeviceTelemetry.CellularBadge(snapshot);
            cellularBadge.Visibility = cellularBadge.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (cellularBadge.Text.Length > 0) cellLabel += $" ({cellularBadge.Text})";
            cellularBadge.ToolTip = cellLabel;
            cellularGlyph.SetLevel(cellular, cellLabel);
            wifiGlyph.Visibility = DeviceTelemetry.ShowWifi(snapshot) ? Visibility.Visible : Visibility.Collapsed;
            wifiGlyph.SetLevel(DeviceTelemetry.WifiLevel(wifi), wifiLabel);
            batteryGlyph.SetLevel(battery, snapshot?.Charging == true, batteryLabel);
            batteryValue.Text = battery.HasValue ? $"{battery}%" : "\u2014";
            batteryValue.Foreground = battery.HasValue ? TextColor : Muted;
            chargingGlyph.Visibility = snapshot?.Charging == true ? Visibility.Visible : Visibility.Collapsed;
            SetTelemetry(chargingGlyph, "\u6B63\u5728\u5145\u7535", true, charging: true);
            batteryValue.ToolTip = batteryLabel;
            AutomationProperties.SetName(batteryValue, batteryLabel);
        }

        static void SetTelemetry(System.Windows.Shapes.Path icon, string label, bool known, bool charging = false)
        {
            icon.Stroke = charging ? Online : known ? TextColor : Muted;
            icon.ToolTip = label;
            AutomationProperties.SetName(icon, label);
        }

        static System.Windows.Shapes.Path AddTelemetry(Panel row, string glyph, string label, double gap = 0, double size = 15)
        {
            var icon = Glyph(glyph, Muted, size);
            icon.Margin = new Thickness(gap, 0, 0, 0);
            icon.ToolTip = label;
            AutomationProperties.SetName(icon, label);
            row.Children.Add(icon);
            return icon;
        }

        static Style CreateStatusActionStyle(Brush idle = null, bool showPersistentFocus = true)
        {
            var border = new FrameworkElementFactory(typeof(Border), "surface");
            border.SetValue(Border.BackgroundProperty, idle ?? Brushes.Transparent);
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
            border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            border.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(presenter);
            var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
            void AddTrigger(DependencyProperty property, DependencyProperty target, object value)
            {
                var trigger = new Trigger { Property = property, Value = property != UIElement.IsEnabledProperty };
                trigger.Setters.Add(new Setter(target, value, "surface"));
                template.Triggers.Add(trigger);
            }
            AddTrigger(UIElement.IsMouseOverProperty, Border.BackgroundProperty, ActionHover);
            AddTrigger(ButtonBase.IsPressedProperty, Border.BackgroundProperty, ActionPressed);
            if (showPersistentFocus) AddTrigger(UIElement.IsKeyboardFocusedProperty, Border.BorderBrushProperty, Accent);
            AddTrigger(UIElement.IsEnabledProperty, UIElement.OpacityProperty, .54);
            AddTrigger(UIElement.IsEnabledProperty, Border.BackgroundProperty, idle ?? Brushes.Transparent);
            var style = new Style(typeof(Button));
            style.Setters.Add(new Setter(Control.TemplateProperty, template));
            return style;
        }

        static Button SystemLauncher(string symbol, string name, string help, Action action)
        {
            const string grid = "M3,2 H9 Q10,2 10,3 V9 Q10,10 9,10 H3 Q2,10 2,9 V3 Q2,2 3,2 Z";
            var glyph = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(symbol switch
                {
                    "apps" => grid + " M15,2 H21 Q22,2 22,3 V9 Q22,10 21,10 H15 Q14,10 14,9 V3 Q14,2 15,2 Z M3,14 H9 Q10,14 10,15 V21 Q10,22 9,22 H3 Q2,22 2,21 V15 Q2,14 3,14 Z M15,14 H21 Q22,14 22,15 V21 Q22,22 21,22 H15 Q14,22 14,21 V15 Q14,14 15,14 Z",
                    "mirror" => "F0 M3,3 H19 Q21,3 21,5 V9 H17 V6 H4 V14 H13 V17 H11 V19 H15 V21 H5 V19 H9 V17 H3 Q1,17 1,15 V5 Q1,3 3,3 Z M17,10 H22 Q24,10 24,12 V21 Q24,23 22,23 H17 Q15,23 15,21 V12 Q15,10 17,10 Z M17,12 V20 H22 V12 Z",
                    "folder" => "M3,5 H9 L12,8 H21 Q23,8 23,10 V18 Q23,21 20,21 H4 Q1,21 1,18 V7 Q1,5 3,5 Z M3,2 H9 L12,5 H21 Q22,5 22,6 H12 L9,4 H3 Z",
                    _ => throw new ArgumentOutOfRangeException(nameof(symbol))
                }),
                Fill = Accent, Stretch = Stretch.Uniform, Width = 24, Height = 24, UseLayoutRounding = true,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var caption = Label(name, 11, TextColor);
            caption.Margin = new Thickness(0, 5, 0, 0);
            caption.TextWrapping = TextWrapping.NoWrap;
            caption.HorizontalAlignment = HorizontalAlignment.Center;
            var content = new StackPanel();
            content.Children.Add(glyph);
            content.Children.Add(caption);
            var button = new Button
            {
                Content = content, Style = LauncherStyle, Width = 64, Height = 62,
                Margin = new Thickness(8, 0, 0, 0), IsEnabled = action != null,
                ToolTip = help, SnapsToDevicePixels = true
            };
            ToolTipService.SetShowOnDisabled(button, true);
            AutomationProperties.SetName(button, name);
            AutomationProperties.SetHelpText(button, help);
            if (action != null) button.Click += (_, _) => action();
            return button;
        }

        static Button StatusButton(string glyph, string name, string tooltip, Action action, Brush color = null)
        {
            var button = new Button
            {
                Content = Glyph(glyph, color ?? Muted, 18), IsEnabled = action != null, Style = StatusActionStyle,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Width = 32, Height = 32, Padding = new Thickness(0), ToolTip = tooltip,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            ToolTipService.SetShowOnDisabled(button, true);
            AutomationProperties.SetName(button, name);
            AutomationProperties.SetHelpText(button, tooltip);
            if (action != null) button.Click += (_, _) => action();
            return button;
        }

        static Button ActionTile(string glyph, string text, string tooltip, Action action, bool compact = false)
        {
            var content = new StackPanel();
            content.Children.Add(Glyph(glyph, action != null && !compact ? Accent : Muted));
            var caption = Label(text, 12, TextColor);
            caption.HorizontalAlignment = HorizontalAlignment.Center;
            caption.Margin = new Thickness(0, 4, 0, 0);
            content.Children.Add(caption);
            var button = new Wpf.Ui.Controls.Button
            {
                Content = content, IsEnabled = action != null, Foreground = TextColor,
                Background = compact ? Brushes.Transparent : Tile,
                HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                MinHeight = compact ? 44 : 57, MinWidth = compact ? 62 : 0,
                Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(8, 4, 8, 4),
                ToolTip = tooltip
            };
            ToolTipService.SetShowOnDisabled(button, true);
            AutomationProperties.SetName(button, text);
            AutomationProperties.SetHelpText(button, tooltip);
            if (action != null) button.Click += (_, _) => action();
            return button;
        }
    }
}
