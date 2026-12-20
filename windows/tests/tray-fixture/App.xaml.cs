using System;using System.Collections.Generic;using System.Reflection;using System.Windows;using System.Windows.Threading;using Wea.App;using Wea.Core;
namespace TrayFixture {
 public partial class App:Application {
  static void Assert(bool b,string message){if(!b)throw new Exception(message);}
  protected override void OnStartup(StartupEventArgs e){base.OnStartup(e);var win=new MainWindow(new Fake());win.Show();var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(500)};timer.Tick+=(s,args)=>{timer.Stop();try{
   var field=typeof(MainWindow).GetField("trayIcon",BindingFlags.Instance|BindingFlags.NonPublic);var tray=(System.Windows.Forms.NotifyIcon)field.GetValue(win);Assert(tray!=null && tray.Visible && tray.Icon!=null,"tray not created");Assert(tray.ContextMenuStrip.Items.Count==2,"tray actions missing");
   if(e.Args.Length>0 && e.Args[0]=="shell"){tray.Text="WEA托盘测试"+System.Diagnostics.Process.GetCurrentProcess().Id;win.Close();var later=new DispatcherTimer{Interval=TimeSpan.FromSeconds(12)};later.Tick+=(o,a)=>{later.Stop();tray.ContextMenuStrip.Items[1].PerformClick();};later.Start();return;}
   if(e.Args.Length>0 && e.Args[0]=="session"){var session=typeof(MainWindow).GetMethod("OnSessionEnding",BindingFlags.Instance|BindingFlags.NonPublic);session.Invoke(win,new object[]{null,null});win.Close();Assert(field.GetValue(win)==null,"session ending did not close and dispose");Console.WriteLine("PASS: session ending allows exit and disposes tray");return;}
   if(e.Args.Length>0 && e.Args[0]=="no-tray"){var menu=tray.ContextMenuStrip;tray.Visible=false;tray.Dispose();menu.Dispose();field.SetValue(win,null);win.Close();Assert(!win.IsVisible,"window should close if tray unavailable");Console.WriteLine("PASS: missing tray does not trap window in background");return;}
   win.Close();Assert(!win.IsVisible && !win.ShowInTaskbar && tray.Visible,"close did not hide");
   var click=typeof(System.Windows.Forms.NotifyIcon).GetMethod("OnMouseClick",BindingFlags.Instance|BindingFlags.NonPublic);Assert(click!=null,"click test missing");click.Invoke(tray,new object[]{new System.Windows.Forms.MouseEventArgs(System.Windows.Forms.MouseButtons.Left,1,0,0,0)});Assert(win.IsVisible && win.ShowInTaskbar,"left click did not restore");
   win.Close();Assert(!win.IsVisible,"second close did not hide");tray.ContextMenuStrip.Items[0].PerformClick();Assert(win.IsVisible && win.ShowInTaskbar,"menu restore failed");
   win.Close();tray.ContextMenuStrip.Items[1].PerformClick();Assert(field.GetValue(win)==null,"tray not disposed on exit");Console.WriteLine("PASS: close hides, left click and menu restore, exit disposes tray");
  }catch(Exception ex){Console.Error.WriteLine(ex);Environment.ExitCode=1;Shutdown(1);}};timer.Start();}
 }
 class Fake:IAppInventorySource {public List<AdbDevice> Discover(){return new List<AdbDevice>();}public List<string> Packages(string t){return new List<string>();}public string Property(string t,AdbHostDiscovery.DeviceProperty p){return "";}}
}
