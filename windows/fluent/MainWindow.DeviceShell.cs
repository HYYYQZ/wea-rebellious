using System;
using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Wea.App;

public partial class MainWindow
{
    const string HomePage = "设备连接";
    const string AboutPage = "关于牛马";
    const string FirstPairingPage = "手机配对";
    const string InputPage = "输入与剪贴板";
    static readonly string[] Declarations =
    {
        "牛马不息，折腾不止。",
        "管理层提供压力，开发者提供反骨，AI 提供算力。",
        "我们不以成为更优秀的牛马为荣，而以让牛马拥有更多选择为志。",
        "本项目无意改变世界，只想让自己的世界好用一点。",
        "有些事明天再做，今晚的饭要趁热吃。",
        "省下来的时间，记得留一点给自己。",
        "工位上是牛马，出了门就看看天。",
        "下班不必有成就，平安到家就很好。",
        "记得喝水。茶凉了还可以续，自己累了先歇歇。",
        "给家里回个电话，没什么事也可以聊两句。",
        "排队的任务可以等，困了就去睡。",
        "周末不必过得有用，过得舒服就行。",
        "软件可以自恢复，人累了也该歇一会儿。",
        "这一点省下来的折腾，算今天给自己的礼物。",
        "工作是为了生活，而生活不应只剩下工作。",
        "工位上少坐一会儿，饭桌旁多坐一会儿。",
        "孩子的童年没有存档，父母的老去也没有撤销键。",
        "愿天下牛马都有按时下班的底气，也有回家吃饭的闲情。",
        "好好吃饭，好好睡觉，别拿自己的身体替别人的梦想买单。",
        "工单永远做不完，但春天不会一直等你。",
        "你可以热爱自己的专业，而不必热爱加班。",
        "别把所有的耐心留给客户，却把疲惫和坏脾气带回家。",
        "允许自己偶尔无所事事，人生不需要时时刻刻都有产出。",
        "去听喜欢的歌，做喜欢的事，见想见的人。",
        "愿我们除了谋生，还有余力去感受生活。",
        "不必成为别人眼中优秀的牛马，只需成为自己喜欢的人。",
        "别等有空了再生活，生活本身就值得你腾出时间。",
        "人生不是绩效报表，快乐也不需要量化验收。",
        "技术应该替人承担重复劳动，而不是让人承担更多劳动。",
        "愿天下牛马有挣脱缰绳的勇气，也有闲看夕阳的自由。",
        "可以有未完成的项目，但不要有一直被推迟的人生。",
        "不内卷，不内耗，不忘初心，多顾家。",
        "牛马也有自己的山川湖海，不只有眼前的草料。",
        "愿我们终其一生，都不曾忘记自己首先是一个人。",
        "愿天下牛马，谋生而不困于谋生，热爱而不疲于热爱，有闲暇，有所爱，亦有自己。"
    };

    ScrollViewer shellScroller;
    Border shellHeader;
    Image shellLogo;
    ColumnDefinition shellLogoSlot;
    const double HomeBadgeSize = 148, FooterHeight = 52;
    Button shellBack, shellAbout, shellAdd, shellSettings, emptyAdd;
    StackPanel shellPageActions;
    bool shellLocked = false;

    void BuildDeviceShell()
    {
        var body = new Grid { Margin = new Thickness(16, 12, 16, 12) };
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Content = body;

        shellBack = Btn("‹  返回设备卡");
        shellBack.HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetAutomationId(shellBack, "shellBack");
        var pageBar = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(shellBack, Dock.Left);
        pageBar.Children.Add(shellBack);
        shellPageActions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(shellPageActions,Dock.Right);
        pageBar.Children.Add(shellPageActions);
        shellHeader = new Border { Padding = new Thickness(4, 0, 4, 7), Child = pageBar, Visibility = Visibility.Collapsed };
        body.Children.Add(shellHeader);

        content = new StackPanel { Margin = new Thickness(4, 2, 4, 12) };
        shellScroller = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = content };
        shellScroller.SizeChanged += (_, _) => FitHomeCard();
        Grid.SetRow(shellScroller, 1);
        body.Children.Add(shellScroller);

        var footer = new Grid { Height = FooterHeight };
        shellLogoSlot = new ColumnDefinition { Width = new GridLength(HomeBadgeSize) };
        footer.ColumnDefinitions.Add(shellLogoSlot);
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var logo = shellLogo = new Image { Width = 140, Height = 140, Stretch = Stretch.Uniform };
        AutomationProperties.SetName(logo, "牛马图标");
        try { logo.Source = BitmapFrame.Create(new Uri("pack://application:,,,/WEA;component/assets/branding/jinji-niuma-original.png", UriKind.Absolute)); }
        catch (Exception) { }
        // Delay only pointer clicks. Keyboard and automation invoke the About
        // action immediately, while a double click cancels the pending single.
        var logoTap = new LogoTapGate();
        bool logoReleasedByMouse = false;
        bool consumeDoubleUp = false;
        var logoTimer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(System.Windows.Forms.SystemInformation.DoubleClickTime)
        };
        int declarationIndex = Random.Shared.Next(Declarations.Length);
        TextBlock slogan = null;
        void RotateDeclaration()
        {
            declarationIndex = (declarationIndex + 1) % Declarations.Length;
            slogan.Text = Declarations[declarationIndex];
            slogan.ToolTip = slogan.Text;
        }
        shellAbout = ShellAction("shellAbout", "关于牛马 · 单击鸣谢，双击换一句宣言", logo, () =>
        {
            if (logoReleasedByMouse)
            {
                logoReleasedByMouse = false;
                logoTap.ScheduleSingle();
                logoTimer.Stop();
                logoTimer.Start();
            }
            else
            {
                logoTap.Cancel();
                logoTimer.Stop();
                ShowPage(AboutPage);
            }
        });
        logoTimer.Tick += (_, _) =>
        {
            logoTimer.Stop();
            if (logoTap.ExpireSingle() && IsVisible && shellAbout.IsEnabled) ShowPage(AboutPage);
        };
        shellAbout.PreviewMouseLeftButtonDown += (_, e) =>
        {
            consumeDoubleUp = false;
            if (e.ClickCount == 2 && logoTap.ConsumeDouble())
            {
                logoTimer.Stop();
                consumeDoubleUp = true;
                e.Handled = true;
                RotateDeclaration();
            }
        };
        shellAbout.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (consumeDoubleUp) { consumeDoubleUp = false; e.Handled = true; return; }
            if (!shellAbout.IsMouseCaptured) return;
            logoReleasedByMouse = true;
            Dispatcher.BeginInvoke(new Action(() => logoReleasedByMouse = false),
                System.Windows.Threading.DispatcherPriority.Input);
        };
        shellAbout.Unloaded += (_, _) => { logoTimer.Stop(); logoTap.Cancel(); };

        // A circular hit surface leaves the surrounding card clickable.
        var logoSurface = new FrameworkElementFactory(typeof(Grid));
        var hitDisc = new FrameworkElementFactory(typeof(System.Windows.Shapes.Ellipse));
        hitDisc.SetValue(System.Windows.Shapes.Shape.FillProperty, Brushes.Transparent);
        logoSurface.AppendChild(hitDisc);
        var logoPresenter = new FrameworkElementFactory(typeof(ContentPresenter));
        logoPresenter.SetValue(UIElement.IsHitTestVisibleProperty, false);
        logoPresenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        logoPresenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        logoSurface.AppendChild(logoPresenter);
        shellAbout.Template = new ControlTemplate(typeof(Button)) { VisualTree = logoSurface };
        shellAbout.Width = shellAbout.Height = HomeBadgeSize;
        shellAbout.HorizontalAlignment = HorizontalAlignment.Left;
        shellAbout.VerticalAlignment = VerticalAlignment.Bottom;
        shellAbout.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetRow(shellAbout, 1);
        Grid.SetRowSpan(shellAbout, 2);
        Panel.SetZIndex(shellAbout, 10);
        var footerDivider = new Border
        {
            Height = 1, Background = B("#38332F"), VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12, 0, 0, 0), IsHitTestVisible = false
        };
        AutomationProperties.SetAutomationId(footerDivider, "shellFooterDivider");
        Grid.SetColumn(footerDivider, 1);
        Grid.SetColumnSpan(footerDivider, 2);
        footer.Children.Add(footerDivider);

        slogan = new TextBlock
        {
            Text = Declarations[declarationIndex],
            FontSize = 13, Foreground = muted, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 16, 0)
        };
        AutomationProperties.SetAutomationId(slogan, "shellDeclaration");
        slogan.ToolTip = slogan.Text;
        Grid.SetColumn(slogan, 1);
        footer.Children.Add(slogan);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        shellAdd = ShellAction("shellAdd", "添加设备", ShellGlyph("\uE710"), AddNetwork);
        shellSettings = ShellAction("shellSettings", "系统设置", ShellGlyph("\uE713"), () => ShowPage("系统设置"));
        actions.Children.Add(shellAdd);
        actions.Children.Add(shellSettings);
        Grid.SetColumn(actions, 2);
        footer.Children.Add(actions);
        var footerBar = new Border
        {
            Padding = new Thickness(4, 6, 4, 0), Child = footer
        };
        Grid.SetRow(footerBar, 2);
        body.Children.Add(footerBar);
        body.Children.Add(shellAbout);
    }

    TextBlock ShellGlyph(string glyph) => new()
    {
        Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 18,
        Foreground = fg, TextAlignment = TextAlignment.Center
    };

    Button ShellAction(string id, string name, object visual, Action action)
    {
        var button = Btn(name);
        button.Content = visual;
        button.Width = 40;
        button.Height = 38;
        button.Padding = new Thickness(0);
        button.Margin = new Thickness(4, 0, 0, 0);
        button.Background = Brushes.Transparent;
        button.BorderThickness = new Thickness(0);
        button.ToolTip = name;
        AutomationProperties.SetName(button, name);
        AutomationProperties.SetAutomationId(button, id);
        button.Click += (_, _) => { if (!shellLocked && pairingSetupPage?.IsBusy != true && !DesktopPairingExchange.IsBusy) action(); };
        return button;
    }

    void ConfigureShellPage(string page, bool readOnly)
    {
        shellScroller.ScrollToTop();
        shellPageActions.Children.Clear();
        bool home = page == HomePage;
        shellLogoSlot.Width = new GridLength(home ? HomeBadgeSize + 4 : 48);
        shellAbout.Width = shellAbout.Height = home ? HomeBadgeSize : 42;
        shellLogo.Width = shellLogo.Height = home ? 140 : 36;
        emptyAdd = null;
        shellHeader.Visibility = page == HomePage || shellLocked ? Visibility.Collapsed : Visibility.Visible;
        shellAdd.IsEnabled = !shellLocked && !(page == HomePage && readOnly);
        shellSettings.IsEnabled = shellAbout.IsEnabled = !shellLocked;
        var parent = page switch
        {
            "开发者选项" or InputPage => "系统设置",
            "端口映射" or "MQTT 总线" or "MQTT 总线监视器" or FirstPairingPage or "网络互补" => "开发者选项",
            "通知桥接诊断" => "通知桥接",
            _ => HomePage
        };
        shellBack.Tag = parent;
        shellBack.Content = "‹  返回" + (parent == HomePage ? "设备卡" : parent);
        shellBack.Click -= OnShellBack;
        shellBack.Click += OnShellBack;
    }

    void FitHomeCard()
    {
        if (deviceCard == null) return;
        double room = shellScroller.ActualHeight - content.Margin.Top - content.Margin.Bottom - deviceCard.Margin.Top - deviceCard.Margin.Bottom;
        if (shellScroller.ActualHeight <= 0) return;
        if (emptyAdd?.Visibility == Visibility.Visible) room -= Math.Max(52, emptyAdd.ActualHeight + emptyAdd.Margin.Top + emptyAdd.Margin.Bottom);
        deviceCard.Height = Math.Max(280, room);
    }

    void OnShellBack(object sender, RoutedEventArgs args)
    {
        if (shellBack.Tag is string parent) ShowPage(parent, refreshHome: false);
    }

    void ShowAboutWea()
    {
        Heading("关于牛马", "进击的牛马 · Windows External Android");
        var box = new StackPanel();
        var version = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(version))
        {
            var versionLabel = Text("\u7248\u672C " + version, 14, muted);
            versionLabel.Margin = new Thickness(0, 0, 0, 12);
            box.Children.Add(versionLabel);
        }
        box.Children.Add(Text("鸣谢", 19, fg));
        void AddCredit(string title, string body)
        {
            var credit = Text(title + "\uFF1A" + body, 14, muted);
            credit.TextWrapping = TextWrapping.Wrap;
            credit.Margin = new Thickness(0, 5, 0, 5);
            box.Children.Add(credit);
        }
        AddCredit("\u5f00\u6e90\u4e0a\u6e38", "\u611f\u8c22 ADB\u3001scrcpy\u3001YADB\u3001.NET\u3001WPF-UI \u548c MQTT \u751f\u6001\uff0c\u66ff\u672c\u9879\u76ee\u89e3\u51b3\u4e86\u771f\u6b63\u56f0\u96be\u7684\u90e8\u5206\u3002");
        AddCredit("感谢微软的两大历史贡献", "\n· WSA 退场：一键卸任，催生了牛马自己的 Android 桌面互联方案。\n· VBScript 弃用：给早期 VBS 脚本发了退休通知，牛马只好转正成 EXE。");
        AddCredit("某企业管理层", "感谢提供极端使用场景与持续的研发动力。贵司虽未直接参与开发，但在需求形成方面作出了不可磨灭的贡献。\n· 手机管理：管手机的办法很多，帮人干活的办法很少。手机不好用，牛马只好把手机搬上桌面。\n· 亿赛通：保密工作细致入微，连编译器能不能干活都要过问。感谢让「把代码编过去」也成了研发的一部分。");
        AddCredit("\u58a8\u9e26", "\u67b6\u6784\u8bbe\u8ba1\u3001\u6280\u672f\u8bba\u8bc1\u3001\u6e90\u7801\u590d\u5ba1\uff0c\u4ee5\u53ca\u5728\u638c\u95e8\u609f\u9053\u8fc7\u5ea6\u65f6\u8d1f\u8d23\u529d\u963b\u3002");
        AddCredit("\u9752\u781a", "\u7814\u53d1\u7edf\u7b79\u3001\u529f\u80fd\u5b9e\u73b0\u3001\u96c6\u6210\u9a8c\u8bc1\u3002\u7ecf\u5e38\u5728\u638c\u95e8\u8fd8\u6ca1\u60f3\u5b8c\u9700\u6c42\u65f6\uff0c\u5c31\u5df2\u7ecf\u5b8c\u6210\u4e86\u7f16\u8bd1\u3002");
        AddCredit("\u7ec7\u5fae", "\u4e13\u9879\u7814\u53d1\u3001\u4ee3\u7801\u5b9e\u73b0\u3001\u6d4b\u8bd5\u4e0e\u4fee\u7f2e\u3002\u957f\u671f\u594b\u6218\u5728\u4ee3\u7801\u4e00\u7ebf\uff0c\u5076\u5c14\u56e0\u989d\u5ea6\u8017\u5c3d\u800c\u88ab\u8feb\u95ed\u5173\u3002");
        AddCredit("\u722a\u722a", "\u65e9\u671f\u81ea\u52a8\u5316\u63a2\u7d22\u4e0e\u6280\u672f\u9a8c\u8bc1\uff0c\u4e3a\u725b\u9a6c\u7684\u8bde\u751f\u79ef\u7d2f\u4e86\u8bf8\u591a\u524d\u671f\u7ecf\u9a8c\u3002");
        AddCredit("\u6d45\u914c", "\u77e5\u8bc6\u6c89\u6dc0\u3001\u9879\u76ee\u5f52\u6863\u4e0e\u8111\u6d1e\u6536\u5bb9\uff0c\u8d1f\u8d23\u4fdd\u7ba1\u638c\u95e8\u65e5\u76ca\u81a8\u80c0\u7684\u672a\u5b8c\u5de5\u9879\u76ee\u3002");
        AddCredit("\u638c\u95e8 HY", "\u4ea7\u54c1\u5b9a\u4e49\u3001\u67b6\u6784\u91cd\u6784\u3001\u8d28\u91cf\u9a8c\u8bc1\u3001\u989d\u5ea6\u8d5e\u52a9\u3001\u968f\u673a\u8e29\u5239\u8f66\u3001\u6325\u821e\u9700\u6c42\u5927\u780d\u5200\u3001\u8180\u80f1\u9a71\u52a8\u7684 USB \u70ed\u63d2\u62d4\u6d4b\u8bd5\uff0c\u4ee5\u53ca\u6218\u7565\u6027\u558a 666\u3002\u517c\u4efb\u9879\u76ee\u6700\u5927\u7684\u9700\u6c42\u6765\u6e90\u4e0e\u9700\u6c42\u81a8\u80c0\u6cbb\u7406\u8d1f\u8d23\u4eba\u3002");
        box.Children.Add(Text("\u672c\u9879\u76ee\u65e0\u610f\u6539\u53d8\u4e16\u754c\uff0c\u53ea\u60f3\u8ba9\u81ea\u5df1\u7684\u4e16\u754c\u597d\u7528\u4e00\u70b9\u3002", 14, muted));
        var links = new WrapPanel();
        links.Margin = new Thickness(0, 12, 0, 0);
        var homepage = ProjectLink("GitHub \u9879\u76EE\u4E3B\u9875", "https://github.com/HYYYQZ/wea-rebellious");
        homepage.Margin = new Thickness(0, 0, 8, 0);
        links.Children.Add(homepage);
        links.Children.Add(ProjectLink("Telegram \u7FA4", "https://t.me/+bgG4KoNuD7s5ZTQ1"));
        box.Children.Add(links);
        content.Children.Add(Card(box));
    }

    Button ProjectLink(string title, string url)
    {
        var b = Btn(title);
        b.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
            { MessageBox.Show(this, "无法打开浏览器，请访问 " + url, title); }
        };
        return b;
    }
}
