#if WEA_LOCAL_DRAFT_PREVIEW
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using System.Threading;

namespace Wea.Fluent;

internal sealed class AppWindowLocalDraft : Window
{
    readonly TextBox editor = new()
    {
        AcceptsReturn = true, AcceptsTab = true, TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, UndoLimit = 100
    };
    internal const string KeyboardHint = "\u672c\u5730\u8f93\u5165\u6846\nEnter \u6362\u884c \u00b7 Shift+Enter \u4e0a\u5c4f\nEsc \u6536\u8d77 \u00b7 Ctrl+Enter \u4e0a\u5c4f\u5e76\u786e\u8ba4";
    readonly TextBlock notice = new()
    {
        Visibility = Visibility.Collapsed, Foreground = new SolidColorBrush(Color.FromRgb(255, 203, 135)),
        TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(2, 6, 2, 0)
    };
    static readonly string[] actionNames = { "\u6362\u884c", "\u4e0a\u5c4f", "\u4e0a\u5c4f\u5e76\u786e\u8ba4" };
    static AppWindowDraftBindings Bindings => AppWindowDraftBindings.Current;
    internal static string CurrentKeyboardHint =>
        AppWindowDraftBindings.NameAt(Bindings.SlotFor(0)) + " " + actionNames[0] + " \u00b7 " +
        AppWindowDraftBindings.NameAt(Bindings.SlotFor(1)) + " " + actionNames[1] + " \u00b7 " +
        AppWindowDraftBindings.NameAt(Bindings.SlotFor(2)) + " " + actionNames[2] + "\nEsc \u6536\u8d77";
    string previousDraft;
    Button restoreDraft;
    readonly DispatcherTimer noticeTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    internal bool HasManualPlacement { get; private set; }

    bool ownerClosing;
    bool composing;
    bool submitting;
    long revision;
    int mayForwardEnter;
    internal Func<Func<bool>, System.Threading.Tasks.Task<bool>> ForwardEnter;
    internal Action SavePlacement;
    internal Func<Func<bool>, System.Threading.Tasks.Task<bool>> ForwardClear;
    internal Func<string, Func<bool>, System.Threading.Tasks.Task<(string Notice, bool Queued)>> SubmitDraft;

    internal AppWindowLocalDraft(IntPtr owner)
    {
        Title = "本地草稿（预览）";
        ShowInTaskbar = false;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        Width = 360; Height = 170;
        new WindowInteropHelper(this).Owner = owner;
        editor.Background = new SolidColorBrush(Color.FromArgb(140, 19, 24, 32));
        editor.Foreground = new SolidColorBrush(Color.FromRgb(240, 245, 251));
        editor.CaretBrush = editor.Foreground;
        editor.BorderThickness = new Thickness(0);
        editor.Padding = new Thickness(10, 8, 10, 8);
        editor.FontSize = 15;
        editor.FocusVisualStyle = null;
        var scrollHost = new FrameworkElementFactory(typeof(ScrollViewer), "PART_ContentHost");
        scrollHost.SetValue(Control.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        scrollHost.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        editor.Template = new ControlTemplate(typeof(TextBox)) { VisualTree = scrollHost };
        var layout = new DockPanel { Margin = new Thickness(9, 0, 9, 9) };
        var grip = new Border
        {
            Height = 23, Background = Brushes.Transparent, Cursor = Cursors.SizeAll,
            Child = new Border
            {
                Width = 32, Height = 3, Background = AppWindowNavigation.CreateDockBorder(),
                CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        grip.MouseLeftButtonDown += (_,e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            HasManualPlacement = true;
            e.Handled = true;
            try { DragMove(); SavePlacement?.Invoke(); }
            catch (InvalidOperationException) { }
        };
        DockPanel.SetDock(grip, Dock.Top);
        DockPanel.SetDock(notice, Dock.Bottom);
        var header = new Grid { Height = 28 };
        header.Children.Add(grip);
        var settings = HeaderButton("\u5feb\u6377\u952e\u8bbe\u7f6e", "M8,3 H12 L13,5 L16,6 L17,9 L16,11 L16,14 L13,15 L12,17 H8 L7,15 L4,14 L4,11 L3,9 L4,6 L7,5 Z M12,10 A2,2 0 1 0 8,10 A2,2 0 1 0 12,10");
        settings.HorizontalAlignment = HorizontalAlignment.Left;
        settings.Click += (_,_)=>OpenShortcuts(settings);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
        tools.Children.Add(settings);
        header.Children.Add(tools);
        restoreDraft = HeaderButton("\u6062\u590d\u4e0a\u6b21\u8349\u7a3f", "M8,8 H3 V3 M3,8 C5,4 10,3 14,5 C18,7 18,13 14,16 C12,17 10,17 8,17");

        restoreDraft.IsEnabled = false;
        restoreDraft.Click += (_,_)=>RestoreDraft();

        var clearRemote = HeaderButton("\u6e05\u7a7a\u624b\u673a\u5f53\u524d\u8f93\u5165\u6846\uff08\u5148\u786e\u8ba4\u624b\u673a\u7126\u70b9\uff0cAndroid 13+\uff09",
            "M3,6 H17 M8,3 H12 M5,6 L6,15 Q6,17 8,17 H12 Q14,17 14,15 L15,6");


        clearRemote.Click += async (_,_) => await RunAndroidKey(ForwardClear,"\u6e05\u7a7a\u672a\u786e\u8ba4\u3002\u68c0\u67e5\u624b\u673a\u7126\u70b9\u548c Android \u7248\u672c\uff1b\u4e0d\u4f1a\u81ea\u52a8\u91cd\u8bd5\u3002");
        tools.Children.Add(clearRemote);
        tools.Children.Add(restoreDraft);
        var hide = HeaderButton("\u6536\u8d77\u8f93\u5165\u6846", "M4,4 L16,16 M16,4 L4,16");
        hide.HorizontalAlignment = HorizontalAlignment.Right;
        hide.Click += (_,_)=>Hide();
        header.Children.Add(hide);
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);
        layout.Children.Add(notice);
        layout.Children.Add(new Border { CornerRadius = new CornerRadius(7), Background = editor.Background,
            Child = editor });
        editor.Background = Brushes.Transparent;
        var surface = new Grid();
        surface.Children.Add(layout);
        var resize = new Thumb
        {
            Width = 19, Height = 19, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom, Cursor = Cursors.SizeNWSE,
            Margin = new Thickness(0,0,2,2), ToolTip = "\u62d6\u52a8\u8c03\u6574\u5927\u5c0f"
        };
        var thumbFace = new FrameworkElementFactory(typeof(Border));
        thumbFace.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        var mark = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path));
        mark.SetValue(System.Windows.Shapes.Path.DataProperty, Geometry.Parse("M4,12 L12,4 M8,12 L12,8"));
        mark.SetValue(System.Windows.Shapes.Path.StrokeProperty, AppWindowNavigation.CreateDockBorder());
        mark.SetValue(System.Windows.Shapes.Path.StrokeThicknessProperty, 1.35);
        mark.SetValue(UIElement.IsHitTestVisibleProperty, false);
        thumbFace.AppendChild(mark);
        resize.Template = new ControlTemplate(typeof(Thumb)) { VisualTree = thumbFace };
        System.Windows.Automation.AutomationProperties.SetName(resize,"\u62d6\u52a8\u8c03\u6574\u5927\u5c0f");
        resize.DragDelta += (_,e) =>
        {
            HasManualPlacement = true;
            Width = Math.Clamp(ActualWidth + e.HorizontalChange, 220, 1800);
            Height = Math.Clamp(ActualHeight + e.VerticalChange, 100, 1200);
        };
        resize.DragCompleted += (_,_)=>SavePlacement?.Invoke();
        surface.Children.Add(resize);
        Content = new Border
        {
            Background = AppWindowNavigation.CreateDockBackground(), BorderBrush = AppWindowNavigation.CreateDockBorder(),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Child = surface
        };
        noticeTimer.Tick += (_,_)=>ClearNotice();
        IsVisibleChanged += (_,_)=>{ if(!IsVisible) ClearNotice(); };
        TextCompositionManager.AddPreviewTextInputStartHandler(editor, (_,_)=>{ composing=true; Volatile.Write(ref mayForwardEnter, 0); });
        TextCompositionManager.AddPreviewTextInputUpdateHandler(editor, (_,_)=>{ composing=true; Volatile.Write(ref mayForwardEnter, 0); });
        // Observe IME completion before TextBox consumes the bubbling text event.
        editor.AddHandler(TextCompositionManager.PreviewTextInputEvent,
            new TextCompositionEventHandler((_,_)=>composing=false), handledEventsToo:true);
        editor.LostKeyboardFocus += (_,_)=>composing=false;
        editor.TextChanged += (_,_) => { revision++; Volatile.Write(ref mayForwardEnter, 0); };
        Deactivated += (_,_) => Volatile.Write(ref mayForwardEnter, 0);
        IsVisibleChanged += (_,_) => { if (!IsVisible) Volatile.Write(ref mayForwardEnter, 0); };
        AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(HandleEditorKey), handledEventsToo:true);
        Closing += (_,e)=>{ if(!ownerClosing) {e.Cancel=true;Hide();} };
    }

    static Button HeaderButton(string label,string path)
    {
        var button = new Button
        {
            Style = AppWindowNavigation.DockButtonStyle(), Width = 30, Height = 26,
            ToolTip = label, Content = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(path), Width = 11, Height = 11, Stretch = Stretch.Uniform,
                Stroke = new SolidColorBrush(Color.FromRgb(240,245,251)), StrokeThickness = 1.9,
                StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round, IsHitTestVisible = false
            }
        };
        System.Windows.Automation.AutomationProperties.SetName(button,label);
        return button;
    }

    void OpenShortcuts(Button button)
    {
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        for (int i=0;i<3;i++)
        {
            int action=i;
            var group = new MenuItem { Header = actionNames[action] };
            for (int j=0;j<3;j++)
            {
                int slot=j;
                var option = new MenuItem { Header = AppWindowDraftBindings.NameAt(slot), IsCheckable = true,
                    IsChecked = Bindings.SlotFor(action)==slot };
                option.Click += (_,_) =>
                {
                    if (!Bindings.Change(action,slot)) ShowNotice("\u65e0\u6cd5\u4fdd\u5b58\u5feb\u6377\u952e\uff0c\u539f\u8bbe\u7f6e\u672a\u6539\u53d8\u3002");
                };
                group.Items.Add(option);
            }
            menu.Items.Add(group);
        }
        menu.Closed += (_,_)=>{ if (IsVisible) editor.Focus(); };
        menu.IsOpen = true;
    }

    void RestoreDraft()
    {
        if (ownerClosing || submitting || previousDraft == null) return;
        string current = editor.Text;
        editor.Text = previousDraft;
        previousDraft = current.Length == 0 ? null : current;
        restoreDraft.IsEnabled = previousDraft != null;
        editor.CaretIndex = editor.Text.Length;
        editor.Focus();
        ClearNotice();
    }

    internal IntPtr Handle => new WindowInteropHelper(this).Handle;

    internal void Open(Action putAtDefault)
    {
        if (!IsVisible)
        {
            HasManualPlacement = false;
            ClearNotice();
            new WindowInteropHelper(this).EnsureHandle();
            putAtDefault?.Invoke();
            Show();
            putAtDefault?.Invoke();
        }
        Activate();
        editor.Focus();
    }

    void ShowNotice(string message)
    {
        if (!IsVisible) return;
        notice.Text = message;
        notice.Visibility = Visibility.Visible;
        noticeTimer.Stop();
        noticeTimer.Start();
    }

    void ClearNotice()
    {
        noticeTimer.Stop();
        notice.Visibility = Visibility.Collapsed;
        notice.Text = string.Empty;
    }

    internal void CloseWithOwner()
    {
        ownerClosing = true;
        previousDraft = null;
        editor.IsUndoEnabled=false;
        editor.Clear();
        Close();
    }

    internal enum EditorCommand { None, Hide, PasteDraft, ForwardAndroidEnter, InsertNewline, IgnoreRepeat }

    internal static EditorCommand GetEditorCommand(Key key, ModifierKeys modifiers, bool isComposing, bool isRepeat) =>
        ResolveCommand(key,modifiers,isComposing,isRepeat,null);

    internal static EditorCommand ResolveCommand(Key key, ModifierKeys modifiers,
        bool isComposing, bool isRepeat, AppWindowDraftBindings bindings)
    {
        if (isComposing) return EditorCommand.None;
        if (key == Key.Escape && modifiers == ModifierKeys.None) return EditorCommand.Hide;
        if (key != Key.Enter) return EditorCommand.None;
        int slot=AppWindowDraftBindings.Slot(modifiers);
        int action=bindings?.ActionAt(slot) ?? slot;
        var command = action switch
        {
            0 when slot != 0 => EditorCommand.InsertNewline,
            1 => EditorCommand.PasteDraft,
            2 => EditorCommand.ForwardAndroidEnter,
            _ => EditorCommand.None
        };
        return isRepeat && command is EditorCommand.PasteDraft or EditorCommand.ForwardAndroidEnter
            ? EditorCommand.IgnoreRepeat : command;
    }

    bool ClearQueuedDraft(long submittedRevision, bool queued)
    {
        if (ownerClosing || !queued || revision != submittedRevision) return false;
        previousDraft = editor.Text;
        restoreDraft.IsEnabled = previousDraft.Length != 0;
        bool undoWasEnabled = editor.IsUndoEnabled;
        editor.IsUndoEnabled = false;
        try { editor.Clear(); }
        finally { editor.IsUndoEnabled = undoWasEnabled; }
        return true;
    }


    async System.Threading.Tasks.Task RunAndroidKey(Func<Func<bool>, System.Threading.Tasks.Task<bool>> send, string uncertain, string forwarded = null)
    {
        if (ownerClosing || !IsVisible) return;
        if (submitting || composing || send == null || !IsActive)
        {
            ShowNotice("\u6682\u4e0d\u80fd\u8f6c\u53d1\uff0c\u8bf7\u786e\u8ba4\u8f93\u5165\u6846\u5df2\u805a\u7126\uff0c\u5e76\u5148\u5b8c\u6210\u4e2d\u6587\u9009\u5b57\u3002");
            return;
        }
        submitting = true;
        Volatile.Write(ref mayForwardEnter, 1);
        try
        {
            if (!await send(() => Volatile.Read(ref mayForwardEnter) == 1))
                ShowNotice(uncertain);
            else if (forwarded != null) ShowNotice(forwarded); else ClearNotice();
        }
        catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { ShowNotice(uncertain); }
        finally
        {
            Volatile.Write(ref mayForwardEnter, 0);
            submitting = false;
        }
    }

    internal static async System.Threading.Tasks.Task<(bool Queued, bool Confirmed, string Notice)> PasteThenConfirmAsync(
        string draft, Func<bool> current,
        Func<string, Func<bool>, System.Threading.Tasks.Task<(string Notice, bool Queued)>> paste,
        Func<Func<bool>, System.Threading.Tasks.Task<bool>> confirm)
    {
        if (!current() || confirm == null) return (false, false, null);
        bool queued = false;
        if (draft.Length != 0)
        {
            if (paste == null) return (false, false, null);
            var result = await paste(draft, current);
            if (!result.Queued) return (false, false, result.Notice);
            queued = true;
        }

        if (!current()) return (queued, false, null);
        try { return (queued, await confirm(current), null); }
        catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return (queued, false, null); }
    }

    async System.Threading.Tasks.Task RunPasteThenConfirm()
    {
        if (ownerClosing || !IsVisible || !IsActive || submitting || composing) return;
        if (ForwardEnter == null)
        {
            ShowNotice("此窗口不支持直接确认，请先用上屏快捷键。");
            return;
        }

        submitting = true;
        long submittedRevision = revision;
        Volatile.Write(ref mayForwardEnter, 1);
        try
        {
            var result = await PasteThenConfirmAsync(editor.Text,
                () => Volatile.Read(ref mayForwardEnter) == 1,
                SubmitDraft, ForwardEnter);
            if (ownerClosing) return;
            ClearQueuedDraft(submittedRevision, result.Queued);
            if (result.Confirmed)
                ClearNotice();
            else
                ShowNotice(result.Notice ?? (result.Queued
                    ? "已排队上屏，未确认 Enter。请查看手机，不会自动重试。"
                    : "未确认手机 Enter。请查看手机，不会自动重试。"));
        }
        catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { if (!ownerClosing) ShowNotice("无法确认上屏，草稿已保留，未发 Enter。"); }
        finally
        {
            Volatile.Write(ref mayForwardEnter, 0);
            submitting = false;
        }
    }

    internal static Key NormalizeEditorKey(Key key, Key imeKey, ModifierKeys modifiers, bool composing) =>
        key == Key.ImeProcessed && !composing && imeKey == Key.Enter &&
        (modifiers is ModifierKeys.Shift or ModifierKeys.Control) ? imeKey : key;

    async void HandleEditorKey(object sender, KeyEventArgs args)
    {
        var modifiers = args.KeyboardDevice.Modifiers;
        var actualKey = NormalizeEditorKey(args.Key, args.ImeProcessedKey, modifiers, composing);
        if (composing && (args.Key == Key.Enter || (args.Key == Key.ImeProcessed && args.ImeProcessedKey == Key.Enter)) &&
            !args.IsRepeat && modifiers != ModifierKeys.None)
            ShowNotice("\u8bf7\u5148\u5b8c\u6210\u8f93\u5165\u6cd5\u9009\u5b57\uff0c\u518d\u6309\u5feb\u6377\u952e\u3002");
        var command = ResolveCommand(actualKey, modifiers, composing, args.IsRepeat, Bindings);
        if (command == EditorCommand.None) return;
        args.Handled = true;
        if (command == EditorCommand.IgnoreRepeat) return;
        if (command == EditorCommand.Hide) Hide();
        else if (command == EditorCommand.InsertNewline)
        {
            var i=editor.SelectionStart;
            editor.SelectedText=Environment.NewLine;
            editor.CaretIndex=i+Environment.NewLine.Length;
        }
        else if (command == EditorCommand.ForwardAndroidEnter)
            await RunPasteThenConfirm();
        else if (!submitting && SubmitDraft != null)
        {
            submitting = true;
            try
            {
                long submittedRevision = revision;
                var result = await SubmitDraft(editor.Text, () => true);
                if (!ownerClosing)
                {
                    ClearQueuedDraft(submittedRevision, result.Queued);
                    if (result.Queued) ClearNotice(); else ShowNotice(result.Notice);
                }
            }
            catch (Exception error) when (error is InvalidOperationException or System.IO.IOException or System.ComponentModel.Win32Exception)
            { if (!ownerClosing) ShowNotice("无法提交，草稿已保留。"); }
            finally { submitting = false; }
        }
    }
}
#endif
