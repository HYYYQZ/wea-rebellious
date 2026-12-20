using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using Wea.Core;

namespace Wea.App;

public partial class MainWindow
{
    bool packageManagementBusy;
    readonly Dictionary<Guid, HashSet<string>> managedMissingPins = new();

    bool IsManagedPackageMissing(Guid id, string package) =>
        managedMissingPins.TryGetValue(id, out var missing) && missing.Contains(package);

    void RefreshAfterPackageChange(Guid id, string name, bool? installed)
    {
        appMetadataCache.Invalidate(id);
        if (recentLaunchTarget?.DeviceId == id) recentLaunchApps.Clear();
        if (name != null && installed.HasValue)
        {
            if (!managedMissingPins.TryGetValue(id, out var missing))
                managedMissingPins[id] = missing = new(StringComparer.Ordinal);
            if (installed.Value) missing.Remove(name);
            else missing.Add(name);
        }
        if (deviceCard != null && pinTarget?.DeviceId == id)
        {
            cardCatalog = null;
            RenderCardPins();
        }
    }

    sealed record PackageRow(ManagedAndroidPackage Package, string Name);
    sealed record PackagePage(Func<IReadOnlyList<AppEntry>,IEnumerable<AppEntry>> Items, Action<ContextMenu,AppEntry,FrameworkElement> Bind);
    sealed record PackageOutcome(string Message, bool Success, bool? Installed, bool Refresh);

    PackagePage AddPackageManagement(Panel parent, AppDeviceChoice choice, Func<bool> pageCurrent, Action onChanged, Action onViewChanged)
    {
        var target = MatchConnectedAppTarget(choice);
        var install = Btn("安装 APK");
        install.Margin = new Thickness(0, 5, 0, 5);
        AutomationProperties.SetAutomationId(install, "androidPackageInstall");
        shellPageActions.Children.Add(install);
        var tools = new WrapPanel { Margin = new Thickness(0,0,0,6) };
        var categories = new ComboBox { Width = 138, Margin = new Thickness(0,0,6,0),
            ItemsSource = new[] { "可启动应用", "用户应用", "系统预装", "已禁用", "已移除", "全部包" }, SelectedIndex = 0 };
        AutomationProperties.SetName(categories, "应用状态分类");
        tools.Children.Add(categories);
        var refreshPackages = Btn("刷新包状态");
        refreshPackages.Margin = new Thickness(0);
        tools.Children.Add(refreshPackages);
        var state = new TextBlock { Foreground = muted, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0,3,0,7), Visibility = Visibility.Collapsed };
        parent.Children.Insert(0, tools);
        parent.Children.Insert(1, state);
        var rows = new Dictionary<string,ManagedAndroidPackage>(StringComparer.Ordinal);
        bool busy = false, loaded = false;
        bool Current() => target != null && pageCurrent() && target == MatchConnectedAppTarget(choice);
        bool Authorized() => Dispatcher.Invoke(Current) && IsConfirmedLaunchTarget(target) && Dispatcher.Invoke(Current);
        string DeviceName() => deviceConnectionSelection.SelectedDevice?.Model?.Replace('_',' ') ?? "已连接手机";
        void SetStatus(string text, bool bad = false)
        {
            state.Text = text; state.Foreground = bad ? orange : muted;
            state.Visibility = String.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }
        void RefreshButtons()
        {
            bool ready = Current() && !busy && !packageManagementBusy;
            install.IsEnabled = refreshPackages.IsEnabled = ready;
        }
        IEnumerable<AppEntry> VisibleItems(IReadOnlyList<AppEntry> apps)
        {
            if (categories.SelectedIndex == 0)
                return apps.Where(a => !rows.TryGetValue(a.Package,out var p) || (p.Installed && !p.Disabled)).ToArray();
            var known = apps.ToDictionary(x=>x.Package,StringComparer.Ordinal);
            return rows.Values.Where(r => categories.SelectedIndex switch
                {
                    1 => r.Installed && !r.System,
                    2 => r.Installed && r.System,
                    3 => r.Installed && r.Disabled,
                    4 => !r.Installed,
                    _ => true
                }).Select(r =>
                {
                    known.TryGetValue(r.Name,out var existing);
                    var cached = appAppearance.Get(target.DeviceId,r.Name);
                    return new AppEntry
                    {
                        Package = r.Name, Label = existing?.Label ?? cached?.Label ?? r.Name,
                        IconPng = existing?.IconPng ?? cached?.IconPng, IsSystem = r.System,
                        HasLauncher = r.Installed && !r.Disabled && existing?.HasLauncher == true
                    };
                }).OrderBy(r=>r.Label,StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
        string Read(string command)
        {
            var r = AdbHostDiscovery.RunPackageShell(target.Epoch,command,Authorized);
            if (r.Code != 0) throw new IOException("Android package query was rejected.");
            return r.Stdout;
        }
        async Task LoadAsync(string message = null, bool bad = false)
        {
            if (!Current()) { SetStatus("请返回设备卡，确认同一台手机连接后重试。",true); return; }
            busy = true;
            RefreshButtons();
            SetStatus(message ?? "正在读取手机的安装状态…",bad);
            try
            {
                var data = await Task.Run(() => AndroidPackageActions.GetCatalog(Read));
                if (!Current()) return;
                rows.Clear();
                foreach (var item in data) rows.Add(item.Name,item);
                if(managedMissingPins.TryGetValue(target.DeviceId,out var missing))
                    foreach(var entry in data.Where(x=>x.Installed)) missing.Remove(entry.Name);
                loaded = true;
                onViewChanged();
                SetStatus(message ?? "",bad);
            }
            catch(Exception)
            {
                rows.Clear(); onViewChanged(); loaded = false;
                SetStatus(message == null ? "未能读取安装状态；请确认手机连接，未执行任何更改。" : message + " 未能刷新安装状态。",true);
            }
            finally { busy = false; RefreshButtons(); }
        }
        async Task RunAsync(PackageChange change, PackageRow row = null, string apk = null, bool installConfirmed = false)
        {
            if (!Current() || busy || packageManagementBusy) return;
            string device = DeviceName();
            string title = ActionLabel(change);
            string detail = row == null ? Path.GetFileName(apk) : row.Name + " (" + row.Package.Name + ")";
            string warning = change switch
            {
                PackageChange.Uninstall => "卸载将删除该用户的应用数据。",
                PackageChange.KeepData => "请求 Android 保留数据，不等于备份，也不保证可恢复。",
                PackageChange.RemovePreinstalled => "仅对主用户移除预装应用。仍可能影响依赖它的功能；不写系统分区。",
                PackageChange.RestorePreinstalled => "仅恢复主用户的安装状态，不保证恢复原有数据。",
                PackageChange.Update => "交由 Android 检查签名和版本，不自动卸载旧包、不强制降级。",
                _ => "只安装这个 APK，不替换已安装的同名包。"
            };
            bool confirmed = installConfirmed || (change == PackageChange.RemovePreinstalled
                ? ShowPreinstalledRemovalWarning(detail,device)
                : MessageBox.Show(this, detail + "\n设备：" + device + "\n目标用户：Android 主用户（0）\n\n" + warning,
                    title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
            if (!confirmed) { SetStatus("已取消，未更改手机。"); return; }
            if (!Current()) { SetStatus("目标设备已变化，未执行。",true); return; }
            busy = packageManagementBusy = true;
            RefreshButtons();
            SetStatus("正在执行：" + title);
            PackageOutcome result;
            bool sent = false;
            try
            {
                result = await Task.Run(() =>
                {
                    if (Read(AndroidPackageActions.CurrentUser).Trim() != "0")
                        return new PackageOutcome("手机当前不在主用户（0），未执行。",false,null,false);
                    var expected = row?.Package.Name;
                    string command;
                    using var file = apk == null ? null : OpenApkForPackageManagement(apk);
                    if (file != null) command = AndroidPackageActions.InstallCommand(change,file.Length);
                    else
                    {
                        var current = AndroidPackageActions.Recheck(expected,Read);
                        if (!AndroidPackageActions.CanChange(current,change))
                            return new PackageOutcome("应用状态已变化或受保护，未执行。",false,null,true);
                        command = AndroidPackageActions.PackageCommand(current,change);
                    }
                    if (!Authorized())
                        return new PackageOutcome("目标设备已变化，未执行。",false,null,false);
                    sent = true;
                    var r = AdbHostDiscovery.RunPackageShell(target.Epoch,command,Authorized,file);
                    if (!AndroidPackageActions.HasSuccessReceipt(change,expected,r.Code,r.Stdout))
                    {
                        string reason = AndroidPackageActions.FailureCode(r.Stdout,r.Stderr);
                        return new PackageOutcome(r.Code==0 ? "未取得明确回执；请刷新确认，不会自动重试。" :
                            "Android 未完成操作" + (reason == null ? "。" : "：" + reason),false,null,true);
                    }
                    if (row != null)
                    {
                        bool expectedInstalled = change == PackageChange.RestorePreinstalled;
                        if (AndroidPackageActions.Recheck(expected,Read).Installed != expectedInstalled)
                            return new PackageOutcome("Android 返回成功，但未核实安装状态；请刷新确认。",false,null,true);
                        return new PackageOutcome("已完成：" + title,true,expectedInstalled,true);
                    }
                    return new PackageOutcome("Android 确认已完成：" + title,true,null,true);
                });
            }
            catch(Exception)
            {
                result = new PackageOutcome(sent ? "操作结果未核实；请先刷新，不会自动重试。" :
                    "未执行。请检查设备连接与 APK 文件。",false,null,sent);
            }
            finally { busy = packageManagementBusy = false; RefreshButtons(); }
            if (result.Refresh) RefreshAfterPackageChange(target.DeviceId,row?.Package.Name,result.Installed);
            if (!Current()) return;
            SetStatus(result.Message,!result.Success);
            if (result.Refresh)
            {
                if (row != null && result.Installed is false && rows.TryGetValue(row.Package.Name,out var removed))
                    rows[row.Package.Name] = removed with { Installed = false };
                onChanged();
                await LoadAsync(result.Message,!result.Success);
            }
        }
        async void ChooseApk(object _, RoutedEventArgs args)
        {
            if (!Current() || packageManagementBusy) return;
            var picker = new OpenFileDialog { Title = "安装 APK", Filter = "Android APK (*.apk)|*.apk",
                Multiselect = false, CheckFileExists = true };
            if (picker.ShowDialog(this) != true || !Current()) { SetStatus("已取消，未更改手机。"); return; }
            var overwrite = new CheckBox { Content = "覆盖已有应用，保留数据（需同签名）", Foreground = fg, Margin = new Thickness(0,8,0,0) };
            bool approved = ShowPackageDialog("安装 APK", Path.GetFileName(picker.FileName), DeviceName(),
                "不勾选时只新装，不替换已有应用。Android 仍会校验签名和版本。", "安装", overwrite, false);
            if (!approved) { SetStatus("已取消，未更改手机。"); return; }
            await RunAsync(overwrite.IsChecked == true ? PackageChange.Update : PackageChange.Install,
                apk:picker.FileName,installConfirmed:true);
        }

        void Bind(ContextMenu menu, AppEntry app, FrameworkElement row)
        {
            var owned = new List<object>();
            int opened = 0;
            void Clear()
            {
                foreach (var item in owned) menu.Items.Remove(item);
                owned.Clear();
            }
            void Add(object item) { owned.Add(item); menu.Items.Add(item); }
            void Populate(ManagedAndroidPackage package)
            {
                var allowed = AndroidPackageActions.OfferedChanges(package);
                if (allowed.Length == 0) return;
                if (menu.Items.Count > 0) Add(new Separator());
                foreach (var change in allowed)
                {
                    var entry = new MenuItem { Header = ActionLabel(change) };
                    if (change == PackageChange.RemovePreinstalled) entry.Foreground = orange;
                    AutomationProperties.SetAutomationId(entry, "androidPackage:" + change);
                    entry.Click += async (_, _) => await RunAsync(change,new PackageRow(package,app.Label));
                    Add(entry);
                }
            }
            menu.Closed += (_, _) => opened++;
            menu.Opened += async (_, _) =>
            {
                int version = ++opened;
                Clear();
                if (!row.IsVisible || !Current() || busy || packageManagementBusy || !AndroidPackageActions.IsPackage(app.Package)) return;
                if (rows.TryGetValue(app.Package,out var managed)) { Populate(managed); return; }
                if (app.IsSystem is bool isSystem)
                {
                    // MQTT metadata can suggest a menu item; package state is
                    // checked again through ADB before any mutation.
                    Populate(new(app.Package,true,isSystem,false));
                    return;
                }
                if (menu.Items.Count > 0) Add(new Separator());
                Add(new MenuItem { Header = "正在核对卸载选项…", IsEnabled = false });
                try
                {
                    var resolved = await Task.Run(()=>AndroidPackageActions.Recheck(app.Package,Read));
                    if (opened != version || !menu.IsOpen || !row.IsVisible || !Current()) return;
                    Clear();
                    Populate(resolved);
                }
                catch(Exception)
                {
                    if (opened != version || !menu.IsOpen) return;
                    Clear();
                    if (menu.Items.Count > 0) Add(new Separator());
                    Add(new MenuItem { Header = "暂无法核对应用状态", IsEnabled = false });
                }
            };
        }

        categories.SelectionChanged += async (_, _) =>
        {
            onViewChanged();
            if (categories.SelectedIndex != 0 && !loaded && !busy && !packageManagementBusy) await LoadAsync();
        };
        refreshPackages.Click += async (_, _) => await LoadAsync();
        install.Click += ChooseApk;
        install.IsEnabled = refreshPackages.IsEnabled = target != null;
        if (target == null) SetStatus("包管理仅支持当前已认证连接的设备。",true);
        return new PackagePage(VisibleItems,Bind);
    }

    bool ShowPreinstalledRemovalWarning(string app, string device) =>
        ShowPackageDialog("警告：移除系统预装应用", app, device,
            "只对 Android 主用户（0）移除，不改写系统分区。但依赖它的功能可能异常，恢复安装也不保证恢复原数据。",
            "仍要移除", null, true);

    bool ShowPackageDialog(string title, string app, string device, string warning, string action,
        FrameworkElement extra, bool dangerous)
    {
        var dialog = new Window { Owner = this, Title = title, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 480, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            Background = bg, Foreground = fg, ShowInTaskbar = false };
        ApplyDarkTitleBar(dialog);
        var body = new StackPanel { Margin = new Thickness(20) };
        dialog.Content = body;
        body.Children.Add(Text(title, 21, dangerous ? orange : fg));
        var context = Text(app + "\n设备：" + device + "\n目标用户：Android 主用户（0）", 14, fg);
        context.TextWrapping = TextWrapping.Wrap;
        context.Margin = new Thickness(0,12,0,8);
        body.Children.Add(context);
        var alert = Text(warning, 13, dangerous ? orange : muted);
        alert.TextWrapping = TextWrapping.Wrap;
        body.Children.Add(alert);
        if (extra != null) body.Children.Add(extra);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0,14,0,0) };
        var cancel = Btn("取消");
        cancel.IsCancel = cancel.IsDefault = true;
        var confirm = Btn(action);
        if (dangerous) { confirm.Background = B("#653A26"); confirm.Foreground = B("#FFD7BC"); }
        confirm.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        body.Children.Add(buttons);
        dialog.Loaded += (_, _) => cancel.Focus();
        return dialog.ShowDialog() == true;
    }

    private static FileStream OpenApkForPackageManagement(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".apk",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Select a single .apk file.");
        var file = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        try
        {
            if (file.Length < 1 || file.Length > AndroidPackageActions.MaximumApkBytes) throw new InvalidDataException("APK size is unsupported.");
            using (var archive = new ZipArchive(file,ZipArchiveMode.Read,true))
                if (archive.GetEntry("AndroidManifest.xml") == null) throw new InvalidDataException("The file does not contain an APK manifest.");
            file.Position = 0;
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    private static string ActionLabel(PackageChange change) => change switch
    {
        PackageChange.Install => "安装 APK",
        PackageChange.Update => "覆盖安装 APK",
        PackageChange.Uninstall => "卸载并删除数据",
        PackageChange.KeepData => "卸载并请求保留数据",
        PackageChange.RemovePreinstalled => "从主用户移除预装应用",
        PackageChange.RestorePreinstalled => "为主用户恢复预装应用",
        _ => throw new ArgumentOutOfRangeException(nameof(change))
    };
}
