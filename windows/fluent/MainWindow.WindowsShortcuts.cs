using System;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;

namespace Wea.App;

public partial class MainWindow
{
    bool windowsShortcutStarting;

    string SendWindowsAppShortcut(CardNotificationTarget target,AppEntry item,Func<bool> stillSelected)
    {
        if (target==null||item.HasLauncher!=true||!DeviceCardPins.IsPackage(item.Package)||!stillSelected())
            return null;
        var picker=new OpenFolderDialog { Title="发送快捷方式到 Windows", Multiselect=false,
            InitialDirectory=Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) };
        if (picker.ShowDialog(this)!=true || !stillSelected()) return null;
        var request=new WindowsShortcutRequest(target.DeviceId,item.Package);
        var cachedIcon=appAppearance.Get(target.DeviceId,item.Package)?.IconPng ?? item.IconPng;
        var icon=WindowsShortcutIcons.GetOrCreate(request,cachedIcon);
        return WindowsToastAppRegistration.SavePlainAppShortcut(picker.FolderName,item.Label,request,icon);
    }

    internal async Task OpenWindowsAppShortcutAsync(WindowsShortcutRequest request)
    {
        if (exiting || windowsShortcutStarting || request==null) return;
        windowsShortcutStarting=true;
        string failure=null;
        try
        {
            long deadline=Environment.TickCount64+45_000;
            while (!exiting && Environment.TickCount64<deadline)
            {
                var target=GetAuthenticatedDeviceTarget(null);
                if (target!=null && target.DeviceId==request.DeviceId && !cardPinLaunching && !packageManagementBusy)
                {
                    bool Current()=>!exiting&&target==GetAuthenticatedDeviceTarget(null);
                    bool adaptive=false;
                    try { adaptive=pinStore.IsAdaptive(target.DeviceId,request.Package); } catch(Exception) {}
                    // The same authenticated launcher as the application menu:
                    // current profile and ADB epoch, verified Android package and runtime.
                    await StartConfirmedAppAsync(target,request.Package,Current,adaptive);
                    return;
                }
                if ((target!=null&&target.DeviceId!=request.DeviceId) ||
                    (rememberedCard!=null&&rememberedCard.ProfileId!=request.DeviceId))
                {
                    failure="快捷方式属于另一台已配对手机，未启动任何应用。";
                    break;
                }
                await Task.Delay(400);
            }
            failure??="没有等到快捷方式对应的手机就绪。请在设备卡确认配对后重试。";
        }
        catch(Exception) { failure="未能打开应用。请确认原手机已连接、应用仍已安装，再重试。"; }
        finally { windowsShortcutStarting=false; }
        if (!exiting && failure!=null)
            MessageBox.Show(failure,"WEA · 应用快捷方式",MessageBoxButton.OK,MessageBoxImage.Information);
    }
}
