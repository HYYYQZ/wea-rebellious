using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Wea.App;
using Wea.Core;

namespace Fixture;

internal static class DeviceShellSmoke
{
    internal static void Run()
    {
        var source = new ShellInventory();
        var window = new MainWindow(source) { ShowInTaskbar = false, Opacity = 0, ShowActivated = false };
        window.Loaded += async (_, _) =>
        {
            try
            {
                A(((Grid)window.Content).ColumnDefinitions.Count == 0, "no sidebar/split columns");
                window.GetType().GetField("portMappingManager", BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(window,
                    new PortMappingManager(new ShellMappingBackend(), new ShellMappingStore()));
                var image = Nodes(FindButton(window,"shellAbout")).OfType<Image>().Single();
                A(image.ActualWidth == 140 && image.ActualHeight == 140, "original logo size restored");
                A(!Nodes(window).OfType<TextBlock>().Any(x=>x.Text=="设备连接" || x.Text.StartsWith("设备控制台")), "no redundant home heading");
                window.Width = window.MinWidth;
                window.Height = window.MinHeight;
                window.UpdateLayout();
                var footer = FindButton(window, "shellAdd");
                var gear = FindButton(window, "shellSettings");
                var line = Find<Border>(window, "shellFooterDivider");
                var artwork = Nodes(FindButton(window,"shellAbout")).OfType<Image>().Single();
                var lineAt = line.TranslatePoint(new Point(0,0), window);
                var logoAt = artwork.TranslatePoint(new Point(0,0), window);
                var plusAt = footer.TranslatePoint(new Point(0,0), window);
                var gearAt = gear.TranslatePoint(new Point(0,0), window);
                A(logoAt.Y + 55 < lineAt.Y && lineAt.Y < logoAt.Y + artwork.ActualHeight,
                    "floating logo straddles lower separator height");
                A(lineAt.X >= logoAt.X + artwork.ActualWidth &&
                    plusAt.Y > lineAt.Y && gearAt.Y == plusAt.Y &&
                    Find<TextBlock>(window,"shellDeclaration").TranslatePoint(new Point(),window).Y > lineAt.Y,
                    "divider clears logo; declaration and buttons sit below");
                var homeLogo = FindButton(window,"shellAbout");
                var homeCard = Nodes(window).OfType<FrameworkElement>().First(x=>x.GetType().Name=="DeviceCardView");
                A(Grid.GetRowSpan(homeLogo)==2 && Panel.GetZIndex(homeLogo)>0 &&
                    homeCard.MinHeight>320 && homeCard.TranslatePoint(new Point(0,homeCard.ActualHeight),window).Y>logoAt.Y+45,
                    "logo overlays the taller home card; footer is not reserved for artwork");
                var slogan = Find<TextBlock>(window, "shellDeclaration").Text;
                A(footer.IsEnabled && gear.IsEnabled && slogan.Length > 3, "footer actions and declaration");
                A(!Nodes(window).OfType<ComboBox>().Any(), "home no longer embeds connection settings");
                Click(FindButton(window,"deviceCardOpenSettings"));
                var deviceDialog=window.OwnedWindows.OfType<Window>().Single();
                A(deviceDialog.IsVisible && ReferenceEquals(deviceDialog.Owner,window), "phone icon opens owned settings");
                await WaitFor(() => Find<ComboBox>(deviceDialog, "选择当前操作设备", byName: true).Items.Count == 0);
                A(FindButton(window,"emptyAddDevice").IsVisible, "first use labeled add");
                await WaitFor(() => ((Button)window.GetType().GetField("refresh", BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(window)).IsEnabled);
                source.Online = true;
                window.GetType().GetMethod("Refresh", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
                await WaitFor(() => Find<ComboBox>(deviceDialog,"选择当前操作设备", byName:true).Items.Count == 1);
                var select = Find<ComboBox>(deviceDialog,"选择当前操作设备", byName:true);
                select.SelectedIndex = 0;
                var selection = select.SelectedItem?.ToString();
                A(selection?.Contains("fixture") == true && !FindButton(window,"emptyAddDevice").IsVisible, "selected fixture and hidden redundant add");
                Click(FindButton(window,"shellAbout"));
                window.UpdateLayout();
                A(!deviceDialog.IsVisible, "leaving device card closes its dialog");
                A(Nodes(window).OfType<TextBlock>().Any(x=>x.Text=="鸣谢"), "logo routes to acknowledgments");
                A(Find<TextBlock>(window,"shellDeclaration").Text==slogan, "slogan does not reroll on navigation");
                Click(FindButton(window,"shellBack"));
                window.UpdateLayout();
                var card = Nodes(window).OfType<FrameworkElement>().First(x=>x.GetType().Name=="DeviceCardView");
                var apps = Nodes(card).OfType<Button>().First(x=>AutomationProperties.GetName(x)=="应用管理" ||
                    Nodes(x).OfType<TextBlock>().Any(t=>t.Text=="应用管理"));
                int readsBeforeApps=source.Reads;
                Click(apps);
                window.UpdateLayout();
                Find<TextBox>(window,"搜索应用名称或包名",byName:true);
                A(!Nodes(window).OfType<TextBlock>().Any(x=>x.Text=="应用管理") &&
                    !Nodes(window).OfType<ComboBox>().Any(), "app management enters list without repeat heading or device picker");
                A(source.Reads==readsBeforeApps, "app page does not rediscover devices via a picker");
                var back = FindButton(window,"shellBack");
                A(back.IsVisible && back.Content.ToString().Contains("返回设备卡"), "persistent explicit back");
                A(!Ancestors(back).OfType<ScrollViewer>().Any(), "back is outside scroll area");
                Click(back);
                window.UpdateLayout();
                Click(FindButton(window,"deviceCardOpenSettings"));
                await WaitFor(() => window.OwnedWindows.OfType<Window>().Any(w=>w.IsVisible));
                var reopened = window.OwnedWindows.OfType<Window>().Single();
                A(Find<ComboBox>(reopened,"选择当前操作设备", byName:true).SelectedItem?.ToString()==selection, "back preserves selected device");
                reopened.Close();
                Console.WriteLine("PASS: 19 device shell checks");
                Environment.ExitCode = 0;
            }
            catch(Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
            finally
            {
                window.GetType().GetField("exiting", BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(window,true);
                window.Close();
                Application.Current.Shutdown(Environment.ExitCode);
            }
        };
        window.Show();
    }

    static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    static Button FindButton(DependencyObject root,string id) => Find<Button>(root,id);
    static T Find<T>(DependencyObject root,string key,bool byName=false) where T:FrameworkElement
    {
        var elements = Nodes(root).OfType<T>();
        if(byName) return elements.First(x=>AutomationProperties.GetName(x)==key);
        return elements.First(x=>AutomationProperties.GetAutomationId(x)==key);
    }
    static IEnumerable<DependencyObject> Nodes(DependencyObject root)
    {
        yield return root;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
            foreach(var n in Nodes(VisualTreeHelper.GetChild(root,i))) yield return n;
    }
    static IEnumerable<DependencyObject> Ancestors(DependencyObject root)
    { for(var p=VisualTreeHelper.GetParent(root);p!=null;p=VisualTreeHelper.GetParent(p)) yield return p; }
    static void A(bool value,string step) { if(!value) throw new Exception(step); }
    static async Task WaitFor(Func<bool> condition)
    {
        for(int attempt=0;attempt<50;attempt++) { await Task.Delay(30); if(condition()) return; }
        throw new TimeoutException("UI did not settle");
    }
    sealed class ShellMappingBackend : IPortMappingBackend
    {
        public IList<AdbPortMappingEntry> List(string transport,PortMappingDirection direction) => new List<AdbPortMappingEntry>();
        public void CreateNoRebind(string t,PortMappingDirection d,int a,int b) => throw new InvalidOperationException("Not supported");
        public void Remove(string t,PortMappingDirection d,int a,int b) => throw new InvalidOperationException("Not supported");
    }
    sealed class ShellMappingStore : IPortMappingConfigurationStore
    {
        public PortMappingConfiguration Load() => PortMappingFileStore.Empty();
        public void Save(PortMappingConfiguration c) => throw new InvalidOperationException("Not supported");
    }
    sealed class ShellInventory : IAppInventorySource
    {
        internal volatile bool Online;
        internal int Reads;
        public List<AdbDevice> Discover(){System.Threading.Interlocked.Increment(ref Reads);return Online?new(){new AdbDevice{Transport="fixture-local", TransportId="404", State="device", Model="fixture"}}:new();}
        public string Property(string transport,AdbHostDiscovery.DeviceProperty p)=>"15";
        public List<string> Packages(string transport)=>new List<string>();
        public IDictionary<string,AppMetadata> Metadata(string transport,IList<string> packages)=>new Dictionary<string,AppMetadata>();
    }
}
