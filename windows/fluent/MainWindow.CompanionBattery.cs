using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Wea.Core;

namespace Wea.App;

public partial class MainWindow
{
    bool companionBatteryBusy;
    void AddCompanionBatteryControls(Panel box)
    {
        var row=new WrapPanel { Margin = new Thickness(0,12,0,0) };
        var read=Btn("\u67E5\u8BE2\u7535\u6C60\u4F8B\u5916");
        var enable=Btn("\u6DFB\u52A0\u725B\u9A6C\u5171\u9E23\u4F8B\u5916");
        var disable=Btn("\u79FB\u9664\u725B\u9A6C\u5171\u9E23\u4F8B\u5916");
        var info=Text("\u4EC5\u4F5C\u7528\u4E8E\u5F53\u524D\u5DF2\u786E\u8BA4\u7684\u624B\u673A\u548C\u6B63\u5F0F\u4F34\u4FA3\u5305\uFF0C\u4E0D\u4FDD\u8BC1\u5382\u5546\u4E0D\u4F1A\u6E05\u7406\u540E\u53F0\u3002",13,muted);
        row.Children.Add(read); row.Children.Add(enable); row.Children.Add(disable);
        box.Children.Add(row);box.Children.Add(info);
        async Task Run(bool? desired)
        {
            if(companionBatteryBusy || readOnlyDeviceRefresh || exiting) return;
            var selected=GetAuthenticatedDeviceTarget(null);
            if(selected is null)
            {
                info.Text="\u8BF7\u5148\u9009\u62E9\u5DF2\u8FDE\u63A5\u5E76\u786E\u8BA4\u914D\u5BF9\u7684\u8BBE\u5907\u3002";
                return;
            }
            companionBatteryBusy=true;
            read.IsEnabled=enable.IsEnabled=disable.IsEnabled=false;
            try
            {
                bool Authorized() => IsLiveNavigationTarget(selected) && Dispatcher.Invoke(() =>
                    !exiting && !readOnlyDeviceRefresh &&
                    SameScreenDevice(GetAuthenticatedDeviceTarget(null),selected));
                bool changed=await Task.Run(()=>AdbHostDiscovery.CompanionBatteryExemption(selected.Epoch, desired, Authorized));
                info.Text=SameScreenDevice(GetAuthenticatedDeviceTarget(null),selected)
                    ? changed ? "\u725B\u9A6C\u5171\u9E23\u7684 Android \u7535\u6C60\u4F8B\u5916\u5DF2\u5F00\u542F\u3002"
                        : "\u725B\u9A6C\u5171\u9E23\u7684 Android \u7535\u6C60\u4F8B\u5916\u672A\u5F00\u542F\u3002"
                    : "\u8BBE\u5907\u5DF2\u5207\u6362\uFF0C\u8BF7\u91CD\u65B0\u67E5\u8BE2\u3002";
            }
            catch(Exception) { info.Text="\u672A\u80FD\u6838\u5B9E\u7535\u6C60\u4F8B\u5916\uFF0C\u8BF7\u68C0\u67E5\u8FDE\u63A5\u3001\u4F34\u4FA3\u662F\u5426\u5DF2\u5B89\u88C5\u4EE5\u53CA\u7CFB\u7EDF\u652F\u6301\u3002"; }
            finally { companionBatteryBusy=false;read.IsEnabled=enable.IsEnabled=disable.IsEnabled=true; }
        }
        read.Click+=async (_,_)=>await Run(null);
        enable.Click+=async (_,_)=>await Run(true);
        disable.Click+=async (_,_)=>await Run(false);
    }
}