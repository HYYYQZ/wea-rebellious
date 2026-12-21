using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Wea.Core;
using Wea.Notification.Ipc;

namespace Wea.App {
 public partial class MainWindow:Window {
  readonly Brush bg=B("#171717"), panel=B("#242424"), fg=B("#F4F4F4"), muted=B("#ACACAC"), orange=B("#FF8A32"), green=B("#70D596");
  StackPanel content; TextBlock status,deviceSelectionStatus; Button refresh; ComboBox deviceSelectionBox; bool updatingDeviceSelection,readOnlyDeviceRefresh; int generation; System.Windows.Threading.DispatcherTimer deviceTimer;
  readonly IAppInventorySource appSource; readonly IBridgeServiceStatusSource bridgeSource; readonly AppMetadataCache appMetadataCache=new AppMetadataCache(); PortMappingManager portMappingManager; MqttPublicBusSession mqttPublicBus; PortMappingPage portMappingPage; MqttBusTestHostPage mqttBusPage; MqttNotificationBridgePage mqttNotificationPage; MqttNotificationControlPage mqttControlPage; NotificationPairingSetupPage pairingSetupPage; readonly DeviceConnectionSelection deviceConnectionSelection=new DeviceConnectionSelection(); bool mqttShutdownPending,mqttShutdownFailed;
  readonly CancellationTokenSource preparationShutdown=new();
  string initializationFeedback, initializationFeedbackTransport, initializationFeedbackTransportId;
  readonly DeviceInitializationRetry firstPairingRetry=new DeviceInitializationRetry();
  System.Windows.Forms.NotifyIcon trayIcon; System.Drawing.Icon trayImage; bool exiting;
  void InitializeTray(){System.Windows.Forms.ContextMenuStrip menu=null;
   try{
    var resource=Application.GetResourceStream(new Uri("pack://application:,,,/WEA;component/assets/branding/tray-niuma.ico",UriKind.Absolute));
    if(resource==null)throw new InvalidOperationException("托盘图标资源不可用");
    using(resource.Stream){trayImage=new System.Drawing.Icon(resource.Stream,System.Windows.Forms.SystemInformation.SmallIconSize);}
    menu=new System.Windows.Forms.ContextMenuStrip();menu.Items.Add("打开进击的牛马",null,(s,e)=>RestoreFromTray());menu.Items.Add("退出",null,(s,e)=>ExitFromTray());
    trayIcon=new System.Windows.Forms.NotifyIcon{Icon=trayImage,Text="进击的牛马 · WEA",ContextMenuStrip=menu,Visible=true};
    trayIcon.MouseClick+=(s,e)=>{if(e.Button==System.Windows.Forms.MouseButtons.Left)RestoreFromTray();};
    if(Application.Current!=null)Application.Current.SessionEnding+=OnSessionEnding;
   }catch(Exception){if(trayIcon!=null){trayIcon.Dispose();trayIcon=null;}if(menu!=null)menu.Dispose();if(trayImage!=null){trayImage.Dispose();trayImage=null;}}
  }
  void OnSessionEnding(object sender,SessionEndingCancelEventArgs e){exiting=true;}
  internal void RestoreFromTray(){if(exiting)return;ShowInTaskbar=true;Show();if(WindowState==WindowState.Minimized)WindowState=WindowState.Normal;Activate();foreach(Window owned in OwnedWindows)if(owned.IsVisible)owned.Activate();}
  void ExitFromTray(){exiting=true;Close();}
  protected override void OnClosing(System.ComponentModel.CancelEventArgs e){if(pairingSetupPage?.IsBusy==true||!DesktopPairingExchange.RequestClose()){e.Cancel=true;return;}if(!exiting && trayIcon!=null){e.Cancel=true;Hide();ShowInTaskbar=false;return;}if(((mqttBusPage!=null&&mqttBusPage.HasActiveResources)||(mqttNotificationPage!=null&&mqttNotificationPage.HasActiveResources)||(mqttPublicBus!=null&&mqttPublicBus.HasActiveResources))&&!mqttShutdownFailed){e.Cancel=true;if(!mqttShutdownPending){mqttShutdownPending=true;CloseAfterMqttShutdown();}return;}base.OnClosing(e);}
  async void CloseAfterMqttShutdown(){preparationShutdown.Cancel();try{var failures=new List<Exception>();if(mqttBusPage!=null&&mqttBusPage.HasActiveResources)try{await mqttBusPage.DisposeAsync();}catch(Exception ex){failures.Add(ex);}if(mqttNotificationPage!=null)try{await mqttNotificationPage.DisposeAsync();}catch(Exception ex){failures.Add(ex);}if(mqttPublicBus!=null)try{await mqttPublicBus.DisposeAsync();}catch(Exception ex){failures.Add(ex);}if(failures.Count>0)throw new AggregateException("MQTT 页面及共享会话清理未能确认。",failures);}catch(Exception ex){mqttShutdownFailed=true;string details=ex is AggregateException aggregate?String.Join(Environment.NewLine,aggregate.Flatten().InnerExceptions.Select(error=>error.GetBaseException().Message)):ex.GetBaseException().Message;MessageBox.Show(this,"MQTT 清理未能确认，将继续退出；进程结束会由操作系统回收句柄。\n\n"+details,"MQTT 公共总线",MessageBoxButton.OK,MessageBoxImage.Warning);}finally{mqttShutdownPending=false;exiting=true;Close();}}
  protected override void OnClosed(EventArgs e){clipboardRestoreTimer?.Stop();StopClipboardAuto();DisposeScreenOff();preparationShutdown.Cancel();if(Application.Current!=null)Application.Current.SessionEnding-=OnSessionEnding;if(deviceTimer!=null){deviceTimer.Stop();deviceTimer=null;}if(mqttControlPage!=null){mqttControlPage.Dispose();mqttControlPage=null;}generation++;if(trayIcon!=null){var menu=trayIcon.ContextMenuStrip;trayIcon.Visible=false;trayIcon.Dispose();if(menu!=null)menu.Dispose();trayIcon=null;}if(trayImage!=null){trayImage.Dispose();trayImage=null;}base.OnClosed(e);}
  [DllImport("dwmapi.dll", PreserveSig=true)] static extern int DwmSetWindowAttribute(IntPtr hwnd,int attribute,ref int value,int size);
  static void ApplyDarkTitleBar(Window window){window.SourceInitialized+=(sender,e)=>{try{IntPtr hwnd=new WindowInteropHelper(window).Handle;int dark=1;int result=DwmSetWindowAttribute(hwnd,20,ref dark,sizeof(int));if(result!=0)DwmSetWindowAttribute(hwnd,19,ref dark,sizeof(int));}catch(DllNotFoundException){}catch(EntryPointNotFoundException){}};}
  static Brush B(string s){return (Brush)new BrushConverter().ConvertFromString(s);}
  static TextBlock Text(string s,double size,Brush color){return new TextBlock{Text=s,FontSize=size,Foreground=color,TextWrapping=TextWrapping.Wrap,VerticalAlignment=VerticalAlignment.Center};}
  Button Btn(string s){return new Wpf.Ui.Controls.Button{Content=s,Foreground=fg,Background=B("#34302D"),Padding=new Thickness(14,9,14,9),Margin=new Thickness(0,5,8,5),Cursor=System.Windows.Input.Cursors.Hand};}
  Border Card(UIElement child){return new Border{Background=panel,CornerRadius=new CornerRadius(14),Padding=new Thickness(18),Margin=new Thickness(0,12,0,0),Child=child};}
  public MainWindow() : this(new SharedAdbInventorySource()) {}
  public MainWindow(IAppInventorySource source) : this(source,new WindowsBridgeServiceStatusSource()) {}
  public MainWindow(IAppInventorySource source, IBridgeServiceStatusSource bridge){if(source==null)throw new ArgumentNullException("source");if(bridge==null)throw new ArgumentNullException("bridge");appSource=source;bridgeSource=bridge;Title="进击的牛马 · WEA";Width=980;Height=650;MinWidth=800;MinHeight=540;Background=bg;Foreground=fg;FontFamily=new FontFamily("Microsoft YaHei UI");WindowStartupLocation=WindowStartupLocation.CenterScreen;ApplyDarkTitleBar(this);
#if WEA_FIRST_SETUP_TEST
   if(DesktopOrdinaryPairingValidation.Enabled){Title+=" [PAIRING VALIDATION - SYNTHETIC]";}else if(DesktopFirstSetupTest.Enabled){Title+=" [FIRST SETUP TEST]";}
#endif
   try { Icon=BitmapFrame.Create(new Uri("pack://application:,,,/WEA;component/assets/branding/tray-niuma.ico",UriKind.Absolute)); } catch {}
   BuildDeviceShell(); InitializeFirstSetupOrTray(); ShowInitialDevicePage(HomePage);
  }

#if !WEA_Z2R_TEST && !WEA_FIRST_SETUP_TEST
  System.Windows.Threading.DispatcherTimer usbRecoveryTimer;
  CancellationTokenSource activeUsbRecovery;
  readonly UsbRecoveryAttempts recoveryAttempts=new UsbRecoveryAttempts();
  int manualPreparation;

  sealed record UsbSessionStamp(Guid ProfileId,string Serial,string Epoch,object Connection);
  UsbSessionStamp usbSessionStamp;
  (Guid Id,string Endpoint)? wirelessResume;
  long wirelessNext;
  int wirelessAttempts;
  string wirelessLastEpoch;
  static string WirelessHintPath=>Path.Combine(Path.GetDirectoryName(UsbResumeHint.PathForCurrentUser()),"wireless-pairing-resume-v1.txt");
  void RememberWireless(Guid id,string endpoint){
   if(id==Guid.Empty||!IsWirelessEndpoint(endpoint))return;
   bool changed=wirelessResume is not { } old||old.Id!=id||old.Endpoint!=endpoint;
   wirelessResume=(id,endpoint);wirelessNext=0;wirelessAttempts=0;wirelessLastEpoch=null;
   if(!changed)return;
   string tmp=WirelessHintPath+"."+Guid.NewGuid().ToString("N")+".tmp";
   try{
    Directory.CreateDirectory(Path.GetDirectoryName(WirelessHintPath));
    File.WriteAllText(tmp,id.ToString("D")+"\n"+endpoint);
    File.Move(tmp,WirelessHintPath,true);
   }catch(IOException){}catch(UnauthorizedAccessException){}
   finally{try{File.Delete(tmp);}catch(IOException){}catch(UnauthorizedAccessException){}}
  }
  void LoadWirelessHint(){
   try {
    var file=new FileInfo(WirelessHintPath);
    if(!file.Exists||file.Length>300||(file.Attributes&FileAttributes.ReparsePoint)!=0)return;
    var lines=File.ReadAllLines(file.FullName);
    if(lines.Length==2&&Guid.TryParseExact(lines[0],"D",out var id)&&id!=Guid.Empty&&
       IsWirelessEndpoint(lines[1])&&GetPortMappingManager().GetDeviceProfiles().Any(p=>p.DeviceId==id)&&
       ProtectedMqttBusCredentialStore.HasDeviceCredential(id))
     wirelessResume=(id,lines[1]);
   }catch(Exception e) when(e is IOException||e is UnauthorizedAccessException||e is InvalidOperationException||e is System.ComponentModel.Win32Exception){}
  }
  void ForgetWireless(){
   wirelessResume=null;wirelessNext=0;wirelessAttempts=0;wirelessLastEpoch=null;
   try{File.Delete(WirelessHintPath);}catch(DirectoryNotFoundException){}
  }
  static bool IsWirelessEndpoint(string value)=>DeviceConnectionSelection.IsExactNetworkEndpoint(value);
  async System.Threading.Tasks.Task RetireDisconnectedUsbAsync(IList<AdbDevice> inventory,Func<bool> mayRetire,CancellationToken token){
   var stamp=usbSessionStamp;
   var session=mqttPublicBus;
   if(stamp==null||session==null||inventory==null)return;
   bool SameSession()=>mayRetire()&&ReferenceEquals(session.Connection,stamp.Connection)&&
    session.DeviceId==stamp.ProfileId&&session.Transport==stamp.Serial;
   if(!SameSession()||UsbRecoveryAttempts.HasCurrentTransport(inventory,stamp.Serial,stamp.Epoch))return;
   if(mqttNotificationPage!=null&&
    !await mqttNotificationPage.SuspendForUsbLossAsync(stamp.ProfileId,SameSession))return;
   if(!await session.StopIfCurrentAsync(SameSession,token))return;
   GetPortMappingManager().ForgetExactConnection(stamp.ProfileId,stamp.Serial,stamp.Epoch);
   usbSessionStamp=null;
   var selected=deviceConnectionSelection.SelectedDevice;
   if(selected!=null&&selected.Transport==stamp.Serial&&selected.TransportId==stamp.Epoch){
    deviceConnectionSelection.Update(inventory,allowSingletonSelection:false);
    RefreshSharedDeviceChooser();
   }
  }
  void StartUsbRecoveryTimer(){
   if(usbRecoveryTimer!=null||exiting)return;
   LoadWirelessHint();
   usbRecoveryTimer=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromSeconds(4)};
   usbRecoveryTimer.Tick+=TryRecoverRememberedUsb;
   usbRecoveryTimer.Start();
   TryRecoverRememberedUsb(null,EventArgs.Empty);
  }
  void StopUsbRecoveryTimer(){
   if(usbRecoveryTimer!=null){
    usbRecoveryTimer.Tick-=TryRecoverRememberedUsb;
    usbRecoveryTimer.Stop();
    usbRecoveryTimer=null;
   }
   activeUsbRecovery?.Cancel();
  }
  async void TryRecoverRememberedUsb(object sender,EventArgs args)=>await RecoverRememberedUsbAsync(false);
  async System.Threading.Tasks.Task RecoverRememberedUsbAsync(bool retry,AdbDevice explicitNetwork=null){
   if(exiting||clearingLocalPairings||preparationShutdown.IsCancellationRequested||activeUsbRecovery!=null||
    Volatile.Read(ref manualPreparation)!=0||(mqttPublicBus?.HasActiveResources==true&&usbSessionStamp==null))return;
   using var attempt=CancellationTokenSource.CreateLinkedTokenSource(preparationShutdown.Token);
   activeUsbRecovery=attempt;
   var token=attempt.Token;
   var version=deviceConnectionSelection.Version;
   bool Current()=>!token.IsCancellationRequested&&Volatile.Read(ref manualPreparation)==0&&deviceConnectionSelection.Version==version;
   try{
    if(mqttPublicBus?.HasActiveResources==true){
     var currentInventory=await System.Threading.Tasks.Task.Run(()=>AdbHostDiscovery.DiscoverRunningServer(800),token);
     if(Current()&&!exiting)await RetireDisconnectedUsbAsync(currentInventory,()=>Current()&&!exiting,token);
     return;
    }
    var selectedBefore=deviceConnectionSelection.SelectedDevice;
    var wireless=retry||selectedBefore!=null&&selectedBefore.Transport!=wirelessResume?.Endpoint?null:wirelessResume;
    if(wireless is { } w&&(rememberedCard!=null&&rememberedCard.ProfileId!=w.Id||
       !GetPortMappingManager().GetDeviceProfiles().Any(p=>p.DeviceId==w.Id)))wireless=null;
    var retryWindow=wirelessAttempts<5&&Environment.TickCount64>=wirelessNext;
    if(wireless!=null&&retryWindow)wirelessNext=Environment.TickCount64+(4000L<<wirelessAttempts++);
    var lastEpoch=wirelessLastEpoch;
    Guid explicitProfile=explicitNetwork==null?Guid.Empty:rememberedCard?.ProfileId??wirelessResume?.Id??Guid.Empty;
    var snapshot=await System.Threading.Tasks.Task.Run(()=>{
     var hint=UsbResumeHint.Load(UsbResumeHint.PathForCurrentUser());

     var inventory=AdbHostDiscovery.DiscoverRunningServer(800);
     if(explicitNetwork!=null)
      return (Hint:hint,Profile:explicitProfile,Network:true,Candidate:DeviceConnectionSelection.FindNetworkResumeCandidate(
       inventory,explicitNetwork.Transport,explicitNetwork.TransportId),Inventory:(IList<AdbDevice>)inventory);
     if(hint!=null&&inventory.Count!=0){
      string epoch=null;
      try{epoch=AdbHostDiscovery.ReadUniqueUsbTransportId(800);}catch(Exception e) when(e is IOException||e is TimeoutException||e is System.Net.Sockets.SocketException||e is InvalidOperationException){}
      var usb=hint.FindCandidate(inventory,epoch);
      if(usb!=null)return (Hint:hint,Profile:hint.ProfileId,Network:false,Candidate:usb,Inventory:(IList<AdbDevice>)inventory);
     }
     if(wireless is { } saved&&Current()){
      var rows=inventory.Where(d=>d?.Transport==saved.Endpoint).Take(2).ToArray();
      if(retryWindow&&(rows.Length==0 || (rows.Length==1 && rows[0].State=="offline"))){
       _=AdbHostDiscovery.ConnectNetwork(saved.Endpoint,1800);
       inventory=AdbHostDiscovery.DiscoverRunningServer(800);
       rows=inventory.Where(d=>d?.Transport==saved.Endpoint).Take(2).ToArray();
      }
      var network=rows.Length==1?DeviceConnectionSelection.FindNetworkResumeCandidate(inventory,saved.Endpoint,rows[0].TransportId):null;
      if(network!=null&&(retryWindow||network.TransportId!=lastEpoch))
       return (Hint:hint,Profile:saved.Id,Network:true,Candidate:network,Inventory:(IList<AdbDevice>)inventory);
     }
     return (Hint:hint,Profile:Guid.Empty,Network:false,Candidate:(AdbDevice)null,Inventory:(IList<AdbDevice>)inventory);
    },token);
    if(!Current()||exiting)return;
    if(snapshot.Candidate==null||snapshot.Profile==Guid.Empty){
     recoveryAttempts.DeviceAbsent();
     if(explicitNetwork!=null)rememberedCardFeedback="\u6240\u9009 TCP/IP \u8FDE\u63A5\u5DF2\u53D8\u5316\uFF0C\u539F\u914D\u5BF9\u4FDD\u7559\u3002";
     else if(retry)rememberedCardFeedback="\u672A\u627E\u5230\u539F\u624B\u673A\u7684\u5DF2\u6388\u6743 USB \u8FDE\u63A5\u3002";
     return;
    }
    var candidate=snapshot.Candidate;
    var current=deviceConnectionSelection.SelectedDevice;
    if(current!=null&&(current.Transport!=candidate.Transport||current.TransportId!=candidate.TransportId))return;
    if(retry)recoveryAttempts.DeviceAbsent();
    if(!snapshot.Network&&!recoveryAttempts.TryBegin(candidate.TransportId,Environment.TickCount64))return;
    UpdateDeviceCard();
    var manager=GetPortMappingManager();
    var session=GetMqttPublicBusSession();
    if(snapshot.Network){
     wirelessLastEpoch=candidate.TransportId;
    }
    var phone=!snapshot.Network
     ?await session.AuthenticateUsbRecoveryAsync(snapshot.Hint,candidate,Current,token)
     :await session.AuthenticateNetworkRecoveryAsync(snapshot.Profile,candidate,Current,token);
    if(phone==null){
     if(Current())rememberedCardFeedback="\u5C1A\u672A\u6536\u5230\u539F\u624B\u673A\u7684 MQTT \u5C31\u7EEA\u56DE\u590D\uFF1B\u914D\u5BF9\u4FDD\u7559\uFF0C\u53EF\u91CD\u8BD5\u3002";
     return;
    }
    rememberedCardFeedback=null;
    usbSessionStamp=new UsbSessionStamp(snapshot.Profile,candidate.Transport,candidate.TransportId,session.Connection);
    if(snapshot.Network)RememberWireless(snapshot.Profile,candidate.Transport);
    if(!Current()||exiting)return;
    // Expose the selection only after the authenticated response. Do not
    // replace an explicit selection made while the probe was in flight.
    if(deviceConnectionSelection.SelectedDevice==null||explicitNetwork!=null)deviceConnectionSelection.Update(snapshot.Inventory,allowSingletonSelection:false);
    if(!deviceConnectionSelection.Select(candidate.Transport,candidate.TransportId))return;
    var target=new DevicePreparationTarget(candidate.Transport,candidate.TransportId,candidate.Model??"Android");
    RefreshSharedDeviceChooser();
    var authenticatedVersion=deviceConnectionSelection.Version;
    var connection=session.Connection;
    bool StillSelected()=>!exiting&&!token.IsCancellationRequested&&
     ReferenceEquals(session.Connection,connection)&&Volatile.Read(ref manualPreparation)==0&&
     deviceConnectionSelection.GetSelectedIfVersion(authenticatedVersion) is { } d&&
     d.Transport==target.Transport&&d.TransportId==target.TransportId;
    var resumed=MqttNotificationBridgePage.ForwardingResumeResult.NotResumed;
    if(MqttNotificationControlProtocol.CanResumeForwarding(phone)&&StillSelected()){
     mqttNotificationPage??=new MqttNotificationBridgePage(manager,session,fg,muted,orange,appAppearance);
     try { resumed=await mqttNotificationPage.ResumeAlreadyEnabledAsync(snapshot.Profile,candidate.Transport,StillSelected); }
     catch(Exception error){System.Diagnostics.Debug.WriteLine("Windows notification resume failed: "+error.GetType().Name);}
    }
    if(StillSelected())SetInitializationFeedback(target,resumed switch {
     MqttNotificationBridgePage.ForwardingResumeResult.Resumed => "\u5df2\u81ea\u52a8\u6062\u590d\u914d\u5bf9\u4e0e\u901a\u77e5\u8ba2\u9605\u3002",
     MqttNotificationBridgePage.ForwardingResumeResult.ToastIdentityMissing => "\u5df2\u81ea\u52a8\u6062\u590d\u914d\u5bf9\uff1b\u5148\u6309\u901a\u77e5\u6865\u63d0\u793a\u6ce8\u518c\u5f53\u524d EXE \u7684 Windows \u901a\u77e5\u8eab\u4efd\u3002",
     MqttNotificationBridgePage.ForwardingResumeResult.ToastIdentityUnavailable => "\u5df2\u81ea\u52a8\u6062\u590d\u914d\u5bf9\uff1bWindows \u901a\u77e5\u8eab\u4efd\u4e0e\u5f53\u524d EXE \u4e0d\u7b26\uff0c\u6216\u65e0\u6cd5\u6838\u9a8c\u3002\u672a\u8986\u76d6\u73b0\u6709\u6ce8\u518c\u3002",
     _ => MqttNotificationControlProtocol.CanResumeForwarding(phone) ? "\u5df2\u81ea\u52a8\u6062\u590d\u914d\u5bf9\uff1bWindows \u901a\u77e5\u8ba2\u9605\u6682\u672a\u6062\u590d\uff0c\u624b\u673a\u5f00\u5173\u672a\u53d8\u3002" : "\u5df2\u81ea\u52a8\u6062\u590d\u914d\u5bf9\uff1b\u672a\u5f00\u542f\u65b0\u7684\u901a\u77e5\u8f6c\u53d1\u3002"
    });
   }catch(OperationCanceledException) when(token.IsCancellationRequested){}
   catch(Exception error){
    System.Diagnostics.Debug.WriteLine("USB recovery paused: "+error.GetType().Name);
    // No automatic action on ambiguous ADB, credential or mapping failures.
    // The normal manual setup remains available.
   }finally{activeUsbRecovery=null;UpdateDeviceCard();}
  }
#endif
  void InitializeFirstSetupOrTray(){
#if WEA_FIRST_SETUP_TEST
   if(DesktopFirstSetupTest.Enabled || DesktopOrdinaryPairingValidation.Enabled) {
    shellLocked=true;
    Closing+=(s,e)=>{ if(!(DesktopOrdinaryPairingValidation.Enabled ? DesktopOrdinaryPairingValidation.RequestClose() : DesktopFirstSetupTest.RequestClose())) e.Cancel=true; };
    return;
   }
#endif
   if(appSource is SharedAdbInventorySource)InitializeTray();
#if !WEA_Z2R_TEST && !WEA_FIRST_SETUP_TEST
   if(appSource is SharedAdbInventorySource){
    Loaded+=(s,e)=>StartUsbRecoveryTimer();
    Closed+=(s,e)=>StopUsbRecoveryTimer();
   }
#endif
  }
  void ShowInitialDevicePage(string page){
   LoadRememberedCard();
#if WEA_FIRST_SETUP_TEST
   if(DesktopFirstSetupTest.Enabled || DesktopOrdinaryPairingValidation.Enabled){ShowPage(page,true);return;}
#endif
   ShowPage(page);
  }
  void Heading(string title,string subtitle){content.Children.Clear();content.Children.Add(new TextBlock{Text=title,FontSize=31,FontWeight=FontWeights.Bold,Foreground=fg,Margin=new Thickness(0,0,0,8)});content.Children.Add(Text(subtitle,14,muted));}
  DeviceCardView deviceCard;
  DevicePreparationControl cardPreparation;
  Button cardReconnect;
  UsbResumeHint rememberedCard;
  string rememberedCardName;

  CardNotificationTarget cardNotificationTarget;
  CardNotificationState cardNotificationState=CardNotificationState.WaitingForBus;
  long nextCardNotificationRead;
  bool cardNotificationReadInFlight, cardNotificationWriteInFlight;
  void ShowPage(string page,bool readOnlyDeviceRefresh=false,bool refreshHome=true){if(pairingSetupPage?.IsBusy==true||DesktopPairingExchange.IsBusy)return;deviceCard=null;if(deviceTimer!=null){deviceTimer.Stop();deviceTimer=null;}ConfigureShellPage(page,readOnlyDeviceRefresh);generation++;if(page==AboutPage){ShowAboutWea();return;}if(page==FirstPairingPage){ShowFirstPairing();return;}if(page==InputPage){ShowInputSettings();return;}if(page=="应用管理"){ShowApps();return;}if(page=="端口映射"){ShowPortMappings();return;}if(page=="MQTT 总线"){ShowMqttBus();return;}if(page=="MQTT 总线监视器"){Heading(page,"仅内存、只读、白名单投影");content.Children.Add(Card(new MqttMonitorPage(()=>mqttPublicBus?.Broker,fg)));return;}if(page=="通知桥接"){ShowBridge();return;}if(page=="通知桥接诊断"){ShowBridgeDiagnostics();return;}if(page=="开发者选项"){ShowDeveloperOptions();return;}if(page=="系统设置"){ShowSettings();return;}if(page!="设备连接"){Heading(page,"功能开发中");var box=new StackPanel();box.Children.Add(Text("此功能尚未实现",19,fg));box.Children.Add(new TextBlock{Text="当前为界面验收原型，不会执行设备操作或展示模拟成功状态。",Foreground=muted,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,12,0,0)});content.Children.Add(Card(box));return;}
   content.Children.Clear();
   this.readOnlyDeviceRefresh=readOnlyDeviceRefresh;
   var details=new StackPanel();
   status=Text("准备检查设备…",14,muted);status.Margin=new Thickness(0,8,0,5);details.Children.Add(status);
   refresh=Btn("刷新设备");refresh.HorizontalAlignment=HorizontalAlignment.Left;refresh.Click+=(s,e)=>Refresh();details.Children.Add(refresh);
   deviceSelectionStatus=Text("请选择当前操作设备，然后确认并准备。",13,muted);
   deviceSelectionBox=new ComboBox{Margin=new Thickness(0,7,0,0),Padding=new Thickness(8),IsEnabled=false};
   System.Windows.Automation.AutomationProperties.SetName(deviceSelectionBox,"选择当前操作设备");
   deviceSelectionBox.SelectionChanged+=(s,e)=>{
    if(updatingDeviceSelection||rememberedCard!=null)return;
    var choice=deviceSelectionBox.SelectedItem as AppDeviceChoice;
    if(choice!=null)deviceConnectionSelection.Select(choice.Transport,choice.TransportId);
    RefreshSharedDeviceChooser();
   };
   cardPreparation=new DevicePreparationControl(GetSelectedPreparationTarget,InitializeSelectedDeviceAsync,fg);
   details.Children.Add(cardPreparation);
   cardReconnect=Btn("\u91CD\u8BD5\u8FDE\u63A5");
   cardReconnect.HorizontalAlignment=HorizontalAlignment.Left;
   cardReconnect.Click+=async (_,_)=>await RetryRememberedCardAsync();
   details.Children.Add(cardReconnect);

   deviceCard=new DeviceCardView(deviceSelectionBox,details,()=>ShowPage("应用管理"),ClickCardNotifications,StartCardMirror,ToggleCardScreenOff,openFiles:()=>ShowPage("文件管理"),openNotificationSettings:()=>ShowPage("通知桥接"),styleSettingsWindow:ApplyDarkTitleBar,toggleClipboard:ClickCardClipboard,openClipboardSettings:()=>ShowPage(InputPage),disconnectWireless:DisconnectCardWireless,readMirrorAudio:ReadCardMirrorAudio,toggleMirrorAudio:ToggleCardMirrorAudio);
   content.Children.Add(deviceCard);
   FitHomeCard();
   if(!readOnlyDeviceRefresh&&!shellLocked){emptyAdd=Btn("＋ 添加设备");emptyAdd.HorizontalAlignment=HorizontalAlignment.Center;emptyAdd.Margin=new Thickness(0,12,0,0);emptyAdd.Click+=(s,e)=>AddNetwork();System.Windows.Automation.AutomationProperties.SetAutomationId(emptyAdd,"emptyAddDevice");content.Children.Add(emptyAdd);}
   if(readOnlyDeviceRefresh)deviceCard.RevealSettings();
   RefreshSharedDeviceChooser();
   if(refreshHome || !deviceConnectionSelection.GetOnlineDevices().Any()) Refresh();
   else status.Text="已保留当前设备选择。";
   deviceTimer=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromSeconds(15)};
   deviceTimer.Tick+=(o,e)=>{if(refresh!=null&&refresh.IsEnabled)Refresh();};deviceTimer.Start();StartClipboardRestoreTimer();
  }
  sealed class InitializationProfileChoice {
   public Guid Id { get; init; } public bool AddThisDesktop { get; init; }
   public string Label { get; init; }
   public override string ToString()=>Label;
  }
  DevicePreparationTarget GetSelectedPreparationTarget(){
   var choice=deviceSelectionBox?.SelectedItem as AppDeviceChoice;
   var current=deviceConnectionSelection.SelectedDevice;
   return choice!=null&&current!=null&&choice.Transport==current.Transport&&choice.TransportId==current.TransportId?new DevicePreparationTarget(choice.Transport,choice.TransportId,choice.Label):null;
  }
  System.Threading.Tasks.Task<DevicePreparationOutcome> InitializeSelectedDeviceAsync(DevicePreparationTarget target)=>
   rememberedCard==null?InitializeWithProfileAsync(target,null):System.Threading.Tasks.Task.FromResult(DevicePreparationOutcome.NotReady);
  System.Threading.Tasks.Task<DevicePreparationOutcome> InitializeRegisteredDeviceAsync(DevicePreparationTarget target,Guid profileId){
   if(profileId==Guid.Empty)return System.Threading.Tasks.Task.FromResult(DevicePreparationOutcome.NotReady);
   return InitializeWithProfileAsync(target,profileId);
  }
  async System.Threading.Tasks.Task<DevicePreparationOutcome> InitializeWithProfileAsync(DevicePreparationTarget target,Guid? priorProfile){
#if !WEA_Z2R_TEST && !WEA_FIRST_SETUP_TEST
   Interlocked.Increment(ref manualPreparation);
   activeUsbRecovery?.Cancel();
   try{return await InitializeSelectedDeviceCoreAsync(target,priorProfile);}
   finally{Interlocked.Decrement(ref manualPreparation);UpdateDeviceCard();}
#else
   return await InitializeSelectedDeviceCoreAsync(target,priorProfile);
#endif
  }
  async System.Threading.Tasks.Task<DevicePreparationOutcome> InitializeSelectedDeviceCoreAsync(DevicePreparationTarget target,Guid? priorProfile){
   try {
#if WEA_FIRST_SETUP_TEST
    if (DesktopOrdinaryPairingValidation.Enabled) {
     long testVersion=deviceConnectionSelection.Version;
     SetInitializationFeedback(target,"\u9694\u79bb\u9a8c\u8bc1\uff1a\u4ec5\u7528\u6d4b\u8bd5\u914d\u7f6e\uff0c\u8bf7\u5728\u624b\u673a\u4e0a\u786e\u8ba4\u3002");
      string diagnostic="not-started";
      var outcome=await System.Threading.Tasks.Task.Run(()=>DesktopOrdinaryPairingValidation.Run(target,()=>
       deviceConnectionSelection.GetSelectedIfVersion(testVersion),
       stage=>diagnostic=stage));
      Title=Title.Split(new[]{" [pairing-stage: "},StringSplitOptions.None)[0]+" [pairing-stage: "+diagnostic+"]";
      return outcome;
    }
    if (DesktopFirstSetupTest.Enabled) {
     var caption = "\u4EC5\u53D1\u9001\u6D4B\u8BD5\u6570\u636E\u5230\u6240\u9009\u624B\u673A\uff1b\u8BF7\u5728\u624B\u673A\u4E0A\u786E\u8BA4\u3002";
     if(MessageBox.Show(this,caption+"\n"+target.Label,"\u9996\u6B21\u8BBE\u7F6E\u6D4B\u8BD5",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return DevicePreparationOutcome.Canceled;
     SetInitializationFeedback(target,"\u8BF7\u5728\u624B\u673A\u4E0A\u786E\u8BA4\u6D4B\u8BD5\u8FDE\u63A5\u3002");
     long selectionVersion=deviceConnectionSelection.Version;
     var result=await System.Threading.Tasks.Task.Run(()=>DesktopFirstSetupTest.Run(target,()=>{
      var selected=deviceConnectionSelection.SelectedDevice;
      return deviceConnectionSelection.Version==selectionVersion?selected:null;
     }));
     if(result==DevicePreparationOutcome.TestAlreadyConfigured)
      SetInitializationFeedback(target,"\u624B\u673A\u5DF2\u6709\u914D\u7F6E\uff1b\u672C\u6B21\u672A\u8986\u76D6\uff0c\u4E5F\u672A\u6838\u9A8C\u81EA\u52A8\u91CD\u8FDE\u3002");
     else SetInitializationFeedback(target,result==DevicePreparationOutcome.TestConfigSaved?"\u624B\u673A\u5DF2\u56DE\u6267\u6D4B\u8BD5\u914D\u7F6E\u4FDD\u5B58\uff1b\u672A\u542F\u52A8 MQTT \u6216\u901A\u77E5\u3002":"\u672A\u6536\u5230\u6D4B\u8BD5\u914D\u7F6E\u4FDD\u5B58\u56DE\u6267\uff1b\u672A\u542F\u52A8 MQTT \u6216\u901A\u77E5\u3002");
     return result;
    }
#endif
    long chosenVersion=deviceConnectionSelection.Version;
    var manager=GetPortMappingManager();
    var profiles=manager.GetDeviceProfiles();
    Guid id;
    if(priorProfile is Guid savedProfile){
     if(savedProfile==Guid.Empty||!profiles.Any(p=>p.DeviceId==savedProfile))return DevicePreparationOutcome.NotReady;
     id=savedProfile;
    }else{
    var choices=new List<InitializationProfileChoice>{new InitializationProfileChoice{Id=Guid.Empty,Label="首次配对"}};
#if WEA_MULTI_DESKTOP_PREVIEW && !WEA_FIRST_SETUP_TEST && !WEA_Z2R_TEST
    choices.Add(new InitializationProfileChoice{AddThisDesktop=true,
     Label="\u6DFB\u52A0\u8FD9\u53F0\u7535\u8111\uff08\u624B\u673A\u5DF2\u914D\u5BF9\u8FC7\uff09"});
#endif
    choices.AddRange(profiles.Select(p=>new InitializationProfileChoice{Id=p.DeviceId,Label=p.Name}));
    var dialog=new Window{Owner=this,Title="确认并准备设备",Width=460,Height=240,WindowStartupLocation=WindowStartupLocation.CenterOwner,Background=bg,Foreground=fg};
    var box=new StackPanel{Margin=new Thickness(20)};
    box.Children.Add(Text("\u9009\u62E9\u9996\u6B21\u914D\u5BF9\u6216\u5DF2\u767B\u8BB0\u8BBE\u5907\uff0c\u6B64\u5904\u4E0D\u4F1A\u5F00\u542F\u901A\u77E5\u8F6C\u53D1\u3002",14,fg));
    var picker=new ComboBox{Margin=new Thickness(0,12,0,8),Padding=new Thickness(8),ItemsSource=choices,SelectedIndex=profiles.Count==0?0:-1};
    box.Children.Add(picker);var confirm=Btn("确认准备");confirm.Click+=(s,e)=>{if(picker.SelectedItem!=null){dialog.DialogResult=true;dialog.Close();}};box.Children.Add(confirm);dialog.Content=box;
    if(dialog.ShowDialog()!=true||picker.SelectedItem is not InitializationProfileChoice chosen)return DevicePreparationOutcome.Canceled;
#if WEA_MULTI_DESKTOP_PREVIEW && !WEA_FIRST_SETUP_TEST && !WEA_Z2R_TEST
    if(chosen.AddThisDesktop)return await AddThisDesktopAsync(target,chosenVersion,manager);
#endif
    id=chosen.Id;
    }
    deviceSelectionStatus.Text="正在准备设备和认证连接；通知转发不会自动开启。";
    if(deviceConnectionSelection.Version!=chosenVersion)return DevicePreparationOutcome.NotReady;
    if(id==Guid.Empty)return await InitializeFirstPairingAsync(target,chosenVersion,manager);
    var session=GetMqttPublicBusSession();
    if(session.HasActiveResources && session.DeviceId!=id)throw new InvalidOperationException("已有其他设备会话，请先停止后再切换。");
    var discovered=await System.Threading.Tasks.Task.Run(()=>AdbHostDiscovery.DiscoverRunningServer(3000));
    DeviceInitializationGuard.RequireCurrentConnection(discovered,target.Transport,target.TransportId);
    var currentSelection=deviceConnectionSelection.SelectedDevice;
    if(deviceConnectionSelection.Version!=chosenVersion||currentSelection==null||currentSelection.Transport!=target.Transport||currentSelection.TransportId!=target.TransportId)throw new InvalidOperationException("所选设备已变化，请重新确认。");

    try { ProtectedMqttBusCredentialStore.ReadRequired(id); }
    catch(Exception){
     SetInitializationFeedback(target,"无法核验已有凭据；没有替换凭据或重新配对。");
     return DevicePreparationOutcome.NotReady;
    }
    if(manager.GetRules().Any(r=>r.DeviceId==id&&!r.IsMqttPreset&&r.DesiredEnabled))throw new InvalidOperationException("该设备有其他启用中的映射，请先在诊断中核对。");
    manager.EnsureMqttPreset(id);
    bool startedHere=!session.HasActiveResources, profileAuthenticated=false;
    object provisionalConnection=null;
    manager.ConfirmDeviceConnectionWithoutReconcile(id,target.Transport,target.TransportId);
    try {
     await session.EnsureStartedAsync(id,target.Transport);
     if(startedHere)provisionalConnection=session.Connection;
     var phone=await ReadPairedStatusAsync(target,chosenVersion,id,session);
     if(phone is null){
      SetInitializationFeedback(target,"\u5DF2\u4FDD\u7559\u65E2\u6709\u914D\u5BF9\uFF0C\u5C1A\u672A\u6536\u5230\u624B\u673A\u7684 MQTT \u5C31\u7EEA\u72B6\u6001\u3002");
      return DevicePreparationOutcome.NotReady;
     }
     profileAuthenticated=true;
     var bridgeRecovered=MqttNotificationBridgePage.ForwardingResumeResult.NotResumed;
#if !WEA_Z2R_TEST
     await RememberAuthenticatedUsbAsync(target,chosenVersion,id,session);
     if(MqttNotificationControlProtocol.CanResumeForwarding(phone)){
      var connection=session.Connection;
      try {
       mqttNotificationPage??=new MqttNotificationBridgePage(manager,session,fg,muted,orange,appAppearance);
       bridgeRecovered=await mqttNotificationPage.ResumeAlreadyEnabledAsync(id,target.Transport,
        ()=>!exiting && ReferenceEquals(session.Connection,connection) &&
         deviceConnectionSelection.GetSelectedIfVersion(chosenVersion) is { } selected &&
         selected.Transport==target.Transport && selected.TransportId==target.TransportId);
      }catch(Exception){}
     }
#endif
     SetInitializationFeedback(target,bridgeRecovered switch {
      MqttNotificationBridgePage.ForwardingResumeResult.Resumed => "\u65E2\u6709\u914D\u5BF9\u5DF2\u8BA4\u8BC1\uFF0CWindows \u901A\u77E5\u8BA2\u9605\u5DF2\u6062\u590D\u3002",
      MqttNotificationBridgePage.ForwardingResumeResult.ToastIdentityMissing => "\u5df2\u6709\u914d\u5bf9\u5df2\u8ba4\u8bc1\uff1b\u5148\u6309\u901a\u77e5\u6865\u63d0\u793a\u6ce8\u518c\u5f53\u524d EXE \u7684 Windows \u901a\u77e5\u8eab\u4efd\u3002",
      MqttNotificationBridgePage.ForwardingResumeResult.ToastIdentityUnavailable => "\u5df2\u6709\u914d\u5bf9\u5df2\u8ba4\u8bc1\uff1bWindows \u901a\u77e5\u8eab\u4efd\u4e0e\u5f53\u524d EXE \u4e0d\u7b26\uff0c\u6216\u65e0\u6cd5\u6838\u9a8c\u3002\u672a\u8986\u76d6\u73b0\u6709\u6ce8\u518c\u3002",
      _ => "\u6536\u5230\u65E2\u6709\u914D\u5BF9\u7684 MQTT \u8BA4\u8BC1\u72B6\u6001\uFF1B\u672A\u786E\u8BA4 Windows \u901A\u77E5\u8BA2\u9605\u5DF2\u6062\u590D\u3002"
     });
     return DevicePreparationOutcome.ManualStatusReceived;
    }catch(Exception){SetInitializationFeedback(target,"电脑已连接，尚未确认所选手机的配对；安全自动交付尚未实现，请等待后续配置。");return DevicePreparationOutcome.NotReady;}
    finally {
     if(startedHere&&!profileAuthenticated)
      await ReleaseProvisionalPairingAsync(manager,session,target,id,provisionalConnection);
    }
   }catch(Exception){SetInitializationFeedback(target,"设备准备未完成。请检查连接或冲突后重试；已登记资料会保留，本次没有更改通知开关。");return DevicePreparationOutcome.NotReady;}
  }
#if WEA_MULTI_DESKTOP_PREVIEW && !WEA_FIRST_SETUP_TEST && !WEA_Z2R_TEST
  async System.Threading.Tasks.Task<DevicePreparationOutcome> AddThisDesktopAsync(
   DevicePreparationTarget target,long chosenVersion,PortMappingManager manager){
   bool StillSelected()=>deviceConnectionSelection.GetSelectedIfVersion(chosenVersion) is { } selected &&
    selected.Transport==target.Transport && selected.TransportId==target.TransportId;
   if(!StillSelected() || manager.GetBoundDevices().Any(x=>x.Transport==target.Transport))
    return DevicePreparationOutcome.NotReady;
   Guid enrolled=Guid.Empty;
   SetInitializationFeedback(target,"\u8BF7\u5728\u624B\u673A\u4E0A\u786E\u8BA4\u6DFB\u52A0\u8FD9\u53F0\u7535\u8111\u3002");
   var result=await System.Threading.Tasks.Task.Run(()=>DesktopPairingExchange.RunAddDesktop(
    target,()=>deviceConnectionSelection.GetSelectedIfVersion(chosenVersion),id=>{
     if(!StillSelected() || manager.GetBoundDevices().Any(x=>x.Transport==target.Transport) ||
        manager.GetDeviceProfiles().Any(x=>x.DeviceId==id))
      throw new InvalidOperationException("This phone already has a local pairing.");
     var credentials=ProtectedMqttBusCredentialStore.ReserveAdditionalDesktop(id);
     enrolled=id;
     return MqttPairingPayload.SerializeUtf8(MqttPortDefaults.PairedDesktopAndroidPort,id,credentials.UserName,credentials.Password);
    }));
   if(result==FirstPairingDelivery.Result.Saved && enrolled!=Guid.Empty){
    if(!StillSelected() || manager.GetBoundDevices().Any(x=>x.Transport==target.Transport) ||
       manager.GetDeviceProfiles().Any(x=>x.DeviceId==enrolled))
     return DevicePreparationOutcome.AddDesktopReceiptUnknown;
    ProtectedMqttBusCredentialStore.ConfirmAdditionalDesktop(enrolled);
    manager.ReserveFirstPairingProfile(enrolled,"\u624B\u673A "+enrolled.ToString("N").Substring(0,8),pairedDesktop:true);
    ProtectedMqttBusCredentialStore.ForgetConfirmedDesktopReservation(enrolled);
    if(mqttPublicBus?.HasActiveResources!=true)
     return await StartFirstPairedBusAsync(target,chosenVersion,manager,enrolled);
    return DevicePreparationOutcome.AddDesktopSaved;
   }
   return result switch {
    FirstPairingDelivery.Result.ReceiptUnknown=>DevicePreparationOutcome.AddDesktopReceiptUnknown,
    FirstPairingDelivery.Result.DesktopConflict=>DevicePreparationOutcome.DesktopConflict,
    FirstPairingDelivery.Result.Rejected=>DevicePreparationOutcome.FirstConfigRejected,
    _=>DevicePreparationOutcome.NotReady
   };
  }
#endif
  async System.Threading.Tasks.Task<DevicePreparationOutcome> InitializeFirstPairingAsync(
   DevicePreparationTarget target,long chosenVersion,PortMappingManager manager){
#if WEA_Z2R_TEST
   return DevicePreparationOutcome.PairingPending;
#else
   if(mqttPublicBus?.HasActiveResources==true||manager.GetBoundDevices().Any(x=>x.Transport==target.Transport)){
    SetInitializationFeedback(target,"\u5DF2\u6709\u4F1A\u8BDD\u6216\u5DF2\u767B\u8BB0\u8BBE\u5907\uff0c\u8BF7\u9009\u62E9\u5DF2\u6709\u914D\u5BF9\u3002");
    return DevicePreparationOutcome.NotReady;
   }
   var id=firstPairingRetry.ForConnection(target.Transport,target.TransportId);
   var reuse=id!=Guid.Empty;
   if(!reuse)id=Guid.NewGuid();
   var reserved=reuse;
   SetInitializationFeedback(target,"\u6B63\u5728\u8FDE\u63A5\u624B\u673A\uff1b\u8BF7\u5728\u624B\u673A\u4E0A\u786E\u8BA4\u4E00\u6B21\u914D\u5BF9\u3002");
   var outcome=await System.Threading.Tasks.Task.Run(()=>DesktopPairingExchange.Run(target,
      ()=>deviceConnectionSelection.GetSelectedIfVersion(chosenVersion),
      id,()=>{
       // This callback only runs after foreground approval on the pinned TLS session.
       if(manager.GetBoundDevices().Any(x=>x.Transport==target.Transport))
        throw new InvalidOperationException("The selected transport already has a desktop binding");
       if(!reserved){
        manager.ReserveFirstPairingProfile(id,"\u624B\u673A "+id.ToString("N").Substring(0,8));
        reserved=true;
       }
       var device=ProtectedMqttBusCredentialStore.GetOrCreateForDevice(id).CreateDeviceClient(id);
       return MqttPairingPayload.SerializeUtf8(MqttPortDefaults.AndroidPort,id,device.UserName,device.Password);
      }));
   if(reserved)firstPairingRetry.Remember(id,target.Transport,target.TransportId);
   if(outcome==FirstPairingDelivery.Result.Saved)
    return await StartFirstPairedBusAsync(target,chosenVersion,manager,id);
   return outcome switch {
    FirstPairingDelivery.Result.ReceiptUnknown=>DevicePreparationOutcome.FirstReceiptUnknown,
    FirstPairingDelivery.Result.Rejected=>DevicePreparationOutcome.FirstConfigRejected,
    _=>DevicePreparationOutcome.NotReady
   };
#endif
  }
#if !WEA_Z2R_TEST
  async System.Threading.Tasks.Task<DevicePreparationOutcome> StartFirstPairedBusAsync(
   DevicePreparationTarget target,long chosenVersion,PortMappingManager manager,Guid id){
   const DevicePreparationOutcome savedOnly=DevicePreparationOutcome.FirstConfigSaved;
   bool StillSelected()=>deviceConnectionSelection.GetSelectedIfVersion(chosenVersion) is { } selected &&
    selected.Transport==target.Transport && selected.TransportId==target.TransportId;
   MqttPublicBusSession session=null;
   object provisionalConnection=null;
   bool authenticated=false, bound=false;
   try {
    if(!StillSelected())return savedOnly;
    var discovered=await System.Threading.Tasks.Task.Run(()=>AdbHostDiscovery.DiscoverRunningServer(3000));
    DeviceInitializationGuard.RequireCurrentConnection(discovered,target.Transport,target.TransportId);
    session=GetMqttPublicBusSession();
    if(!StillSelected()||session.HasActiveResources)return savedOnly;
    manager.ConfirmDeviceConnectionWithoutReconcile(id,target.Transport,target.TransportId);
    bound=true;
    SetInitializationFeedback(target,"\u914D\u7F6E\u5DF2\u4FDD\u5B58\uFF0C\u6B63\u5728\u6838\u9A8C MQTT \u8FDE\u63A5\u3002");
    await session.EnsureStartedAsync(id,target.Transport);
    provisionalConnection=session.Connection;
#if !WEA_FIRST_SETUP_TEST
    // The foreground TLS exchange has already confirmed a saved configuration
    // on this exact selected phone. Remember it before waiting for MQTT, but
    // do not make the card actionable or promote the session without its ACK.
    await RememberAuthenticatedUsbAsync(target,chosenVersion,id,session,markAuthenticated:false);
#endif
    if(await ReadPairedStatusAsync(target,chosenVersion,id,session) is not null){
     authenticated=true;
     await RememberAuthenticatedUsbAsync(target,chosenVersion,id,session);
     return DevicePreparationOutcome.FirstBusAuthenticated;
    }
   }catch(Exception){}
   finally{
    if(bound&&!authenticated)
     await ReleaseProvisionalPairingAsync(manager,session,target,id,provisionalConnection);
    UpdateDeviceCard();
   }
   return savedOnly;
  }
#endif
  static async System.Threading.Tasks.Task ReleaseProvisionalPairingAsync(PortMappingManager manager,
   MqttPublicBusSession session,DevicePreparationTarget target,Guid id,object provisionalConnection){
   try {
    bool released=provisionalConnection==null?!session.HasActiveResources:
     await session.StopIfCurrentAsync(()=>session.DeviceId==id&&session.Transport==target.Transport&&
      ReferenceEquals(session.Connection,provisionalConnection),CancellationToken.None);
    if(released)manager.ForgetExactConnection(id,target.Transport,target.TransportId);
   }catch(Exception error){System.Diagnostics.Debug.WriteLine("Pending device session cleanup: "+error.GetType().Name);}
  }
  System.Threading.Tasks.Task<MqttNotificationControlProtocol.Status> ReadPairedStatusAsync(
   DevicePreparationTarget target,long chosenVersion,Guid id,MqttPublicBusSession session){
   var connection=session.Connection;
   bool StillCurrent()=>!exiting && deviceConnectionSelection.GetSelectedIfVersion(chosenVersion) is { } selected &&
    selected.Transport==target.Transport && selected.TransportId==target.TransportId &&
    session.DeviceId==id && session.Transport==target.Transport &&
    connection is not null && ReferenceEquals(session.Connection,connection) && session.IsConnected;
   return ReadWhenSubscribedAsync();
   async System.Threading.Tasks.Task<MqttNotificationControlProtocol.Status> ReadWhenSubscribedAsync(){
    if(!await PairedStatusRead.WaitForCommandsAsync(StillCurrent,async token=>
       (await session.Broker.GetConnectedClientsAsync(token)).Any(c=>c.SubscribedTopics.Contains(
        $"wea/devices/{id:D}/commands",StringComparer.Ordinal)),TimeSpan.FromSeconds(20),preparationShutdown.Token))return null;
    return await PairedStatusRead.WaitAsync(StillCurrent,async token=>{
    var response=await PairedStatusRead.RequestWithClockMarginAsync((wireLifetime,waitToken)=>
     connection.RequestAsync($"wea/devices/{id:D}/commands",
      MqttNotificationControlProtocol.EncodeRequest(MqttNotificationControlProtocol.Action.Status),
      wireLifetime,id.ToString("D"),waitToken),token);
    return MqttNotificationControlProtocol.ReadStatus(response,id);
    },phone=>phone.MqttEnabled&&phone.MqttConnected,preparationShutdown.Token);
   }
  }

#if !WEA_Z2R_TEST
  async System.Threading.Tasks.Task RememberAuthenticatedUsbAsync(DevicePreparationTarget target,long chosenVersion,
   Guid id,MqttPublicBusSession session,bool markAuthenticated=true){
   var connection=session.Connection;
   bool StillCurrent()=>!exiting && connection is not null && ReferenceEquals(session.Connection,connection) &&
    session.IsConnected && session.DeviceId==id && session.Transport==target.Transport &&
    deviceConnectionSelection.GetSelectedIfVersion(chosenVersion) is { } d &&
    d.Transport==target.Transport && d.TransportId==target.TransportId;
   if(!StillCurrent())return;
#if !WEA_FIRST_SETUP_TEST
   if(markAuthenticated && IsWirelessEndpoint(target.Transport)){
    RememberWireless(id,target.Transport);
    usbSessionStamp=new UsbSessionStamp(id,target.Transport,target.TransportId,connection);
    return;
   }
#endif
   try{
    var hint=await System.Threading.Tasks.Task.Run(()=>{
     var usbEpoch=AdbHostDiscovery.ReadUniqueUsbTransportId(800);
     if(!StringComparer.Ordinal.Equals(usbEpoch,target.TransportId))return null;
     var inventory=AdbHostDiscovery.DiscoverRunningServer(800);
     return UsbResumeHint.FromObserved(id,target.Transport,target.TransportId,inventory,usbEpoch);
    });
    if(hint!=null&&StillCurrent()){
     hint.Save(UsbResumeHint.PathForCurrentUser());
     LoadRememberedCard();
#if !WEA_FIRST_SETUP_TEST
     if(markAuthenticated)usbSessionStamp=new UsbSessionStamp(id,target.Transport,target.TransportId,connection);
#endif
    }
   }catch(Exception){
    // An unavailable or ambiguous USB observation must not fail manual pairing.
   }
  }
#endif

  void SetInitializationFeedback(DevicePreparationTarget target,string value){
   var selected=deviceConnectionSelection.SelectedDevice;
   if(selected==null||selected.Transport!=target.Transport||selected.TransportId!=target.TransportId)return;
   initializationFeedbackTransport=target.Transport;initializationFeedbackTransportId=target.TransportId;initializationFeedback=value;
   deviceSelectionStatus.Text=value;UpdateDeviceCard();
  }
  void ShowBridge(){
   Heading("通知桥接","选择已登记设备，一键启用或停用通知转发");
   var diagnostics=Btn("通知桥诊断");
   diagnostics.Margin=new Thickness(0,5,0,5);
   diagnostics.Click+=(s,e)=>ShowPage("通知桥接诊断");
   System.Windows.Automation.AutomationProperties.SetAutomationId(diagnostics,"openNotificationBridgeDiagnostics");
   shellPageActions.Children.Add(diagnostics);
   try{if(mqttNotificationPage==null)mqttNotificationPage=new MqttNotificationBridgePage(GetPortMappingManager(),GetMqttPublicBusSession(),fg,muted,orange,appAppearance);if(mqttControlPage==null)mqttControlPage=new MqttNotificationControlPage(mqttNotificationPage,GetPortMappingManager(),fg,muted,orange,ShowFirstNotificationSetup);content.Children.Add(mqttControlPage);}
   catch(Exception error){var box=new StackPanel();box.Children.Add(Text("通知桥配置不可用。",18,orange));box.Children.Add(Text("检查已登记设备的 #15 身份绑定及受保护的认证凭据。",13,muted));box.Children.Add(Text(error.GetBaseException().Message,12,orange));content.Children.Add(Card(box));}
  }
  void ShowFirstNotificationSetup(){
   ShowPage("设备连接",true);
  }
  void ShowFirstPairing(){
   Heading("手机配对","为当前已确认的设备准备配置");
   try{if(mqttNotificationPage==null)mqttNotificationPage=new MqttNotificationBridgePage(GetPortMappingManager(),GetMqttPublicBusSession(),fg,muted,orange,appAppearance);pairingSetupPage=new NotificationPairingSetupPage(mqttNotificationPage,ShowFirstNotificationSetup,()=>MessageBox.Show(this,"此入口仅供开发诊断。剪贴板可能保留配置，当前没有已验证的安全交接方式；是否继续？","确认准备配对",MessageBoxButton.YesNo,MessageBoxImage.Question)==MessageBoxResult.Yes,fg);content.Children.Add(Card(pairingSetupPage));}
   catch(Exception error){content.Children.Add(Card(Text("配对设置不可用："+error.GetBaseException().Message,13,orange)));}
  }
  void ShowBridgeDiagnostics(){
   Heading("通知桥接详细诊断","通知桥设置 / 当前连接、点击诊断及 Toast 注册管理");
   try{if(mqttNotificationPage==null)mqttNotificationPage=new MqttNotificationBridgePage(GetPortMappingManager(),GetMqttPublicBusSession(),fg,muted,orange,appAppearance);content.Children.Add(mqttNotificationPage);_=mqttNotificationPage.RefreshDiagnosticsContextAsync();}
   catch(Exception error){content.Children.Add(Card(Text("详细诊断不可用："+error.GetBaseException().Message,13,orange)));}
  }
  void ShowDeveloperOptions(){
   Heading("开发者选项","高级映射、匿名合成 Broker 与详细 MQTT 诊断");
   var box=new StackPanel();box.Children.Add(Text("普通用户只需在“通知桥接”中选择已登记设备并启停。以下页面用于首次配对、故障排查和受控合成测试。",14,muted));
   var mappings=Btn("设备身份与端口映射");mappings.HorizontalAlignment=HorizontalAlignment.Left;mappings.Click+=(s,e)=>ShowPage("端口映射");box.Children.Add(mappings);
   var bus=Btn("MQTT 公共总线测试");bus.HorizontalAlignment=HorizontalAlignment.Left;bus.Click+=(s,e)=>ShowPage("MQTT 总线");box.Children.Add(bus);
   var monitor=Btn("MQTT 总线监视器");monitor.HorizontalAlignment=HorizontalAlignment.Left;monitor.Click+=(s,e)=>ShowPage("MQTT 总线监视器");box.Children.Add(monitor);
   var pairing=Btn("配对配置诊断");pairing.HorizontalAlignment=HorizontalAlignment.Left;pairing.Click+=(s,e)=>ShowPage(FirstPairingPage);box.Children.Add(pairing); AddCompanionBatteryControls(box);
   content.Children.Add(Card(box));
  }
  void UpdateDeviceCard(){
   if(deviceCard==null)return;
   var selected=deviceConnectionSelection.SelectedDevice;
   int count=deviceConnectionSelection.GetOnlineDevices().Count;
   bool cardBound=rememberedCard!=null;
   var authenticated=GetAuthenticatedCardTarget();
   if(cardBound&&authenticated==null)selected=null;
   cardPreparation.Visibility=cardBound?Visibility.Collapsed:Visibility.Visible;
   cardReconnect.Visibility=cardBound?Visibility.Visible:Visibility.Collapsed;
   cardReconnect.IsEnabled=cardBound&&authenticated==null&&!RememberedCardBusy;
   string boundStatus=RememberedCardBusy?"\u6B63\u5728\u6062\u590D\u539F\u914D\u5BF9":"\u7B49\u5F85\u539F\u624B\u673A\u8FDE\u63A5";
   if(cardBound&&authenticated==null)
    deviceSelectionStatus.Text=rememberedCardFeedback??"\u5DF2\u4FDD\u7559\u539F\u914D\u5BF9\u3002\u8BF7\u8FDE\u63A5\u539F\u624B\u673A\u5E76\u786E\u8BA4 ADB \u6388\u6743\uFF0C\u4E0D\u9700\u91CD\u65B0\u7ED1\u5B9A\u3002";
   deviceSelectionBox.Visibility=!cardBound&&(count>1||(count==1&&selected==null))?Visibility.Visible:Visibility.Collapsed;
   var key=GetCardNotificationTarget();
   if(key!=cardNotificationTarget){
    cardNotificationTarget=key;
    nextCardNotificationRead=0;
    cardNotificationState=CardNotificationState.WaitingForBus;
   }
   deviceCard.Update(selected,count,deviceSelectionStatus.Text,cardNotificationState,
    !readOnlyDeviceRefresh&&key!=null&&!cardNotificationWriteInFlight,rememberedCardName,boundStatus);
   deviceCard.UpdateWirelessDisconnect(authenticated!=null&&IsWirelessEndpoint(authenticated.Transport),
    readOnlyDeviceRefresh||Volatile.Read(ref manualPreparation)!=0);
   UpdateCardPins();
   deviceCard.UpdateMirror(!readOnlyDeviceRefresh&&!cardMirrorStarting&&GetAuthenticatedCardTarget()!=null);
   DrawScreenOff();
   UpdateCardTelemetry();
   RefreshCardClipboard();
   if(!readOnlyDeviceRefresh&&IsVisible&&key!=null&&!cardNotificationReadInFlight&&!cardNotificationWriteInFlight&&Environment.TickCount64>=nextCardNotificationRead)
    ReadCardNotification(key);
  }
  CardNotificationTarget GetCardNotificationTarget() => mqttNotificationPage==null ? null : GetAuthenticatedCardTarget();
  CardNotificationTarget GetAuthenticatedCardTarget() => deviceCard==null?null:GetAuthenticatedDeviceTarget(deviceCard);
  // App management is a separate page; leaving the card does not disconnect the authenticated device.
  CardNotificationTarget GetAuthenticatedDeviceTarget(DeviceCardView card){
   var selected=deviceConnectionSelection.SelectedDevice;
   var session=mqttPublicBus;
   if(selected==null||session?.IsConnected!=true||session.DeviceId==Guid.Empty||
    !StringComparer.Ordinal.Equals(session.Transport,selected.Transport)||String.IsNullOrWhiteSpace(selected.TransportId)||
    session.Connection==null||!MatchesRememberedCard(selected,session))return null;
   return new CardNotificationTarget(card,deviceConnectionSelection.Version,session.DeviceId,selected.Transport,selected.TransportId,session.Connection);
  }
  async void ClickCardNotifications(){
   if(cardNotificationWriteInFlight)return;
   var target=GetCardNotificationTarget();
   bool? enable=CardNotificationAction.DesiredState(cardNotificationState);
   if(readOnlyDeviceRefresh||target==null||!enable.HasValue)return;
   bool Current()=>!exiting&&!mqttShutdownPending&&IsVisible&&target==GetCardNotificationTarget();
   cardNotificationWriteInFlight=true;
   try{
    cardNotificationState=CardNotificationState.Switching;
    UpdateDeviceCard();
    if(enable.Value&&MessageBox.Show(this,"开启后，这台手机的通知内容会显示在本机 Windows 横幅或通知中心，并可能由 Windows 保留。要开启通知转发吗？",
       "开启通知转发",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes){
     if(Current())cardNotificationState=CardNotificationState.Off;
     return;
    }
    if(!Current())return;
    var result=await mqttNotificationPage.SetDeviceCardForwardingAsync(target.DeviceId,target.Transport,target.Epoch,enable.Value,Current);
    if(Current())cardNotificationState=result;
   }catch(Exception){if(Current())cardNotificationState=CardNotificationState.Error;}
   finally{
    cardNotificationWriteInFlight=false;
    nextCardNotificationRead=Environment.TickCount64+15000;
    if(!exiting&&deviceCard!=null)UpdateDeviceCard();
   }
  }
  async void ReadCardNotification(CardNotificationTarget target){
   cardNotificationReadInFlight=true;
   nextCardNotificationRead=Environment.TickCount64+15000;
   if(cardNotificationState==CardNotificationState.WaitingForBus){
    cardNotificationState=CardNotificationState.Checking;
    UpdateDeviceCard();
   }
   bool Current()=>!exiting&&IsVisible&&target==GetCardNotificationTarget();
   try{
    var result=await mqttNotificationPage.ReadDeviceCardStatusAsync(target.DeviceId,target.Transport,Current);
    if(Current()&&!cardNotificationWriteInFlight)cardNotificationState=result;
   }catch(Exception){if(Current()&&!cardNotificationWriteInFlight)cardNotificationState=CardNotificationState.Error;}
   finally{
    cardNotificationReadInFlight=false;
    if(!exiting&&deviceCard!=null)UpdateDeviceCard();
   }
  }
  void RefreshSharedDeviceChooser(){if(deviceSelectionBox==null||deviceSelectionStatus==null)return;var available=deviceConnectionSelection.GetOnlineDevices();if(emptyAdd!=null){emptyAdd.Visibility=available.Count==0?Visibility.Visible:Visibility.Collapsed;FitHomeCard();}var selected=deviceConnectionSelection.SelectedDevice;updatingDeviceSelection=true;deviceSelectionBox.Items.Clear();foreach(var device in available){string model=String.IsNullOrWhiteSpace(device.Model)?"Android 设备":device.Model.Replace('_',' ');deviceSelectionBox.Items.Add(new AppDeviceChoice{Transport=device.Transport,TransportId=device.TransportId,Label=model+" · "+device.Transport});}if(selected!=null)foreach(var item in deviceSelectionBox.Items){var choice=item as AppDeviceChoice;if(choice!=null&&choice.Transport==selected.Transport&&choice.TransportId==selected.TransportId){deviceSelectionBox.SelectedItem=item;break;}}updatingDeviceSelection=false;deviceSelectionBox.IsEnabled=available.Count>0;if(selected!=null)deviceSelectionStatus.Text=initializationFeedback!=null&&selected.Transport==initializationFeedbackTransport&&selected.TransportId==initializationFeedbackTransportId?initializationFeedback:"已选择设备；点击确认并准备设备。";else if(available.Count==0)deviceSelectionStatus.Text="没有已授权在线设备；不会自动选择身份或清理映射。";else deviceSelectionStatus.Text="发现 "+available.Count+" 台设备；请选择当前目标后确认。";deviceSelectionStatus.Foreground=selected==null?orange:muted;UpdateDeviceCard();if(portMappingPage!=null)portMappingPage.RefreshSharedSelection();}
  PortMappingManager GetPortMappingManager(){if(portMappingManager==null)portMappingManager=new PortMappingManager(new AdbHostPortMappingBackend(),new PortMappingFileStore());return portMappingManager;}
  MqttPublicBusSession GetMqttPublicBusSession(){if(mqttPublicBus==null)mqttPublicBus=new MqttPublicBusSession(GetPortMappingManager());return mqttPublicBus;}
  void ShowPortMappings(){
   Heading("端口映射","管理按设备隔离的 ADB TCP Forward / Reverse；复用已运行的本机 ADB Host");
   try{portMappingPage=new PortMappingPage(GetPortMappingManager(),deviceConnectionSelection,delegate{return AdbHostDiscovery.DiscoverRunningServer(3000);},delegate{ShowPage("设备连接",true);});content.Children.Add(portMappingPage);}
   catch(Exception){portMappingPage=null;var box=new StackPanel();box.Children.Add(Text("端口映射配置无法读取。",18,orange));box.Children.Add(Text("未连接、启动或重启 ADB 服务；请检查本机映射配置文件后重试。",13,muted));content.Children.Add(Card(box));}
  }
  void ShowMqttBus(){
   Heading("MQTT 公共总线","Broker 测试宿主 · 仅本机回环 · 默认关闭");
   try{if(mqttBusPage==null)mqttBusPage=new MqttBusTestHostPage(GetPortMappingManager(),fg,muted,orange);content.Children.Add(mqttBusPage);}
   catch(Exception){var box=new StackPanel();box.Children.Add(Text("MQTT 端口映射配置无法读取。",18,orange));box.Children.Add(Text("修复本地端口映射配置后重试；不会启动或修改 ADB 映射。",13,muted));content.Children.Add(Card(box));}
  }
  void ShowSettings(){
   Heading("系统设置","管理输入、剪贴板及其他功能配置");
   AddPairedDeviceSettings();
   var box=new StackPanel();box.Children.Add(Text("输入与剪贴板",19,fg));box.Children.Add(new TextBlock{Text="中文输入增强、剪贴板同步和相关策略",Foreground=muted,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,8)});
   var open=Btn("配置输入与剪贴板");open.HorizontalAlignment=HorizontalAlignment.Left;open.Click+=(s,e)=>ShowPage(InputPage);box.Children.Add(open);var developer=Btn("开发者选项");developer.HorizontalAlignment=HorizontalAlignment.Left;developer.Click+=(s,e)=>ShowPage("开发者选项");box.Children.Add(developer);content.Children.Add(Card(box));
  }
  void ShowInputSettings(){
   Heading("输入与剪贴板","系统设置 / 输入与剪贴板");
   var nativeClipboard = ScrcpyApplicationLauncher.DeclaresNativeTextClipboard(Path.Combine(AppContext.BaseDirectory, "scrcpy-test-manifest.json"));
#if WEA_REVERSE_CLIPBOARD_PREVIEW
   if (!nativeClipboard && !ScrcpyApplicationLauncher.DeclaresDraftReverse(Path.Combine(AppContext.BaseDirectory, "scrcpy-test-manifest.json")))
    AddReverseClipboardPreview();
#endif
   var clipboardBox=new StackPanel();
   if(nativeClipboard) {
    var mirrorTextSetting=new CheckBox{Content="桌面镜像双向文字剪贴板",IsChecked=MirrorTextEnabled(),Foreground=fg,Margin=new Thickness(0,8,0,0)};
    var mirrorTextHelp=Text("默认开启，只在桌面镜像中同步；关闭镜像即停止。修改后下次打开镜像生效。",13,muted);
    bool restoring=false;
    void SaveMirrorText(bool value){
     if(restoring)return;
     try{SetMirrorTextEnabled(value);mirrorTextHelp.Text="下次打开桌面镜像时生效。";}
     catch(Exception e) when(e is IOException||e is UnauthorizedAccessException){
      restoring=true;mirrorTextSetting.IsChecked=MirrorTextEnabled();restoring=false;
      mirrorTextHelp.Text="无法保存设置。请检查本机设置目录的权限。";
     }
    }
    mirrorTextSetting.Checked+=(_,_)=>SaveMirrorText(true);
    mirrorTextSetting.Unchecked+=(_,_)=>SaveMirrorText(false);
    clipboardBox.Children.Add(mirrorTextSetting);clipboardBox.Children.Add(mirrorTextHelp);
   }
   clipboardBox.Children.Add(Text("电脑到手机剪贴板",19,fg));
   var clipboardState=Text("默认关闭。发送时读取当前剪贴板，手机端也需启用接收。",13,muted);
   clipboardBox.Children.Add(clipboardState);
   clipboardBox.Children.Add(new TextBlock{Text="\u81EA\u52A8\u53D1\u9001\u9ED8\u8BA4\u5173\u95ED\u3002\u624B\u52A8\u5F00\u542F\u540E\u6309\u914D\u5BF9\u8BBE\u5907\u8BB0\u4F4F\uFF0C\u539F\u8BBE\u5907\u91CD\u8FDE\u540E\u53EA\u53D1\u9001\u65B0\u590D\u5236\u7684\u5185\u5BB9\uFF1B\u672A\u6807\u8BB0\u4E3A\u654F\u611F\u7684\u5E94\u7528\u5199\u5165\u4E5F\u53EF\u80FD\u540C\u6B65\u3002",Foreground=muted,TextWrapping=TextWrapping.Wrap});
   bool clipboardWasEnabled=false;
   var currentClipboardTarget=GetAuthenticatedDeviceTarget(null);
   if(currentClipboardTarget!=null&&mqttPublicBus?.ClipboardPublishingEpoch(currentClipboardTarget.DeviceId).HasValue==true){clipboardWasEnabled=true;clipboardState.Text="当前设备的剪贴板连接已允许；手机就绪和内容传输尚未验证。";}
   if(clipboardAutoSource!=null){clipboardAutoFeedback=value=>clipboardState.Text=value;clipboardState.Text="自动发送已开启；未标记的程序写入也可能同步。";}
   var clipboardTimer=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};
   clipboardTimer.Tick+=(_,_)=>{if(clipboardWasEnabled){var current=GetAuthenticatedDeviceTarget(null);if(current==null||mqttPublicBus?.ClipboardPublishingEpoch(current.DeviceId).HasValue!=true){clipboardWasEnabled=false;clipboardState.Text="设备或会话已变化，剪贴板连接已关闭。";}}};
   clipboardBox.Unloaded+=(_,_)=>clipboardTimer.Stop();clipboardTimer.Start();
   var clipboardActions=new WrapPanel();
   var enableClipboard=Btn("允许当前设备的剪贴板连接");
   var disableClipboard=Btn("关闭剪贴板连接");
   var sendClipboard=Btn(nativeClipboard?"发送剪贴板图片到此设备":"发送当前剪贴板到此设备");
   var startClipboardAuto=Btn("开启自动发送");var stopClipboardAuto=Btn("关闭自动发送");
   startClipboardAuto.Click+=async (_,_)=>{startClipboardAuto.IsEnabled=false;try{var target=GetAuthenticatedDeviceTarget(null);if(await StartClipboardAutoAsync(value=>clipboardState.Text=value,target))SaveClipboardPreference(target,true,value=>clipboardState.Text=value);}catch(Exception){clipboardState.Text="自动发送不可用：请确认设备及手机接收订阅。";}finally{startClipboardAuto.IsEnabled=true;}};
   stopClipboardAuto.Click+=(_,_)=>DisableRememberedClipboard(GetAuthenticatedDeviceTarget(null),value=>clipboardState.Text=value);
   enableClipboard.Click+=async (_,_)=>{
    var target=GetAuthenticatedDeviceTarget(null);
    if(target==null){clipboardState.Text="请先连接并确认设备及公共总线。";return;}
    var session=mqttPublicBus; enableClipboard.IsEnabled=false;
    try{await session.EnableClipboardAsync(target.DeviceId,target.Transport,()=>!exiting&&ReferenceEquals(session,mqttPublicBus)&&target==GetAuthenticatedDeviceTarget(null),()=>deviceConnectionSelection.GetSelectedIfVersion(target.SelectionVersion) is { } selected&&selected.Transport==target.Transport&&selected.TransportId==target.Epoch);clipboardWasEnabled=true;clipboardState.Text="当前设备的剪贴板连接已允许；手机就绪和内容传输尚未验证。";}
    catch(Exception){clipboardState.Text="设备连接已变化或不可用，请重新确认。";}
    finally{enableClipboard.IsEnabled=true;}
   };
   disableClipboard.Click+=(_,_)=>{DisableRememberedClipboard(GetAuthenticatedDeviceTarget(null),value=>clipboardState.Text=value);mqttPublicBus?.DisableClipboard();clipboardWasEnabled=false;};
   sendClipboard.Click+=async (_,_)=>{
    var target=GetAuthenticatedDeviceTarget(null);var session=mqttPublicBus;
    if(target==null||session==null||!session.ClipboardPublishingEpoch(target.DeviceId).HasValue){clipboardState.Text="请先确认设备并启用剪贴板连接。";return;}
    bool Current()=>!exiting&&ReferenceEquals(session,mqttPublicBus)&&target==GetAuthenticatedDeviceTarget(null);
    sendClipboard.IsEnabled=false;
    try{
     await session.VerifyClipboardAsync(target.DeviceId,target.Transport,Current);
     if(!Current()||!session.ClipboardPublishingEpoch(target.DeviceId).HasValue)throw new InvalidOperationException();
     byte[] payload=ReadClipboardPayload(out bool png);
     if(!Current()||!session.ClipboardPublishingEpoch(target.DeviceId).HasValue)throw new InvalidOperationException();
     var matched=await session.SendClipboardAsync(target.DeviceId,target.Transport,png,payload,Current);clipboardState.Text=matched?"已提交总线，手机结果待确认。":"已提交总线，但当前没有手机订阅；手机未确认接收。";
    }catch(Exception){clipboardState.Text="发送失败：设备不可用或剪贴板内容不支持。";}
    finally{sendClipboard.IsEnabled=true;}
   };
   clipboardActions.Children.Add(enableClipboard);clipboardActions.Children.Add(disableClipboard);clipboardActions.Children.Add(sendClipboard);clipboardActions.Children.Add(startClipboardAuto);clipboardActions.Children.Add(stopClipboardAuto);clipboardBox.Children.Add(clipboardActions);content.Children.Add(Card(clipboardBox));
   var box=new StackPanel();box.Children.Add(Text("配置项规划",19,fg));box.Children.Add(new TextBlock{Text="功能尚未实现，以下为规划内容，当前不可配置或生效。",Foreground=orange,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,12)});
   foreach(string item in new[]{"中文输入及输入增强开关","剪贴板双向同步","同步方向及行为","输入相关参数","剪贴板过滤规则"})box.Children.Add(new TextBlock{Text="•  "+item,Foreground=fg,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,5,0,5)});content.Children.Add(Card(box));
  }
  void Refresh(){if(refresh==null || !refresh.IsEnabled)return;int current=++generation;var target=status;var button=refresh;bool readOnly=readOnlyDeviceRefresh;target.Foreground=muted;target.Text="正在检查 ADB 设备…";button.IsEnabled=false;
   ThreadPool.QueueUserWorkItem(delegate {string result;bool ok=false;List<AdbDevice> discovered=null;try{var devices=readOnly?AdbHostDiscovery.DiscoverRunningServer(3000):appSource.Discover();discovered=devices;ok=true;if(devices.Count==0)result="未发现已连接设备。请连接 USB 或通过 ADB 建立网络连接并完成授权。";else{var lines=new List<string>();foreach(var d in devices){string state=d.State=="device"?"已连接":d.State=="unauthorized"?"等待设备授权":d.State=="offline"?"离线":d.State;string line=(String.IsNullOrEmpty(d.Model)?"Android 设备":d.Model.Replace('_',' '))+"  ·  "+state+"\n连接地址 / 标识："+d.Transport;if(d.State=="device"){if(readOnly)line+="\n只读设备选择模式：未查询系统详情。";else try{string version=appSource.Property(d.Transport,AdbHostDiscovery.DeviceProperty.AndroidRelease);string sdk=appSource.Property(d.Transport,AdbHostDiscovery.DeviceProperty.SdkVersion);line+="\nAndroid "+(String.IsNullOrWhiteSpace(version)?"未知":version)+" · SDK "+(String.IsNullOrWhiteSpace(sdk)?"未知":sdk);}catch(Exception){line+="\n系统详情暂不可用";}}lines.Add(line);}result=String.Join("\n\n",lines.ToArray());}}catch(Exception ex){result=readOnly?("无法只读检查现有 ADB Host："+ex.Message+"\n本路径不会启动或重启共享服务。"):("无法检查 ADB："+ex.Message+"\n请检查程序自带的 ADB 依赖；如端口被其他程序占用，请排查后重试。");} Dispatcher.BeginInvoke(new Action(delegate{if(current!=generation)return;if(ok){LoadRememberedCard();deviceConnectionSelection.Update(discovered,allowSingletonSelection:rememberedCard==null);if(portMappingManager!=null)portMappingManager.RefreshSessionBindings(discovered);}else{deviceConnectionSelection.Clear();if(portMappingManager!=null)portMappingManager.ClearSessionBindings();}RefreshSharedDeviceChooser();target.Text=result;target.Foreground=ok?fg:orange;button.IsEnabled=true;}));});
  }
  sealed class AppDeviceChoice { public string Transport; public string TransportId; public string Label; public override string ToString(){return Label;} }
  void ShowApps(){
   content.Children.Clear();
   if(rememberedCard!=null&&GetAuthenticatedDeviceTarget(null)==null){
    Heading("\u5E94\u7528\u7BA1\u7406","\u539F\u624B\u673A\u8FDE\u63A5\u5C1A\u672A\u6062\u590D\uFF0C\u8BF7\u8FD4\u56DE\u8BBE\u5907\u5361\u91CD\u8BD5\u3002");
    return;
   }
   long entrySelectionVersion=deviceConnectionSelection.Version;
   var entryDevice=deviceConnectionSelection.SelectedDevice;
   var selected=entryDevice==null?null:new AppDeviceChoice {Transport=entryDevice.Transport,TransportId=entryDevice.TransportId};
   bool IsEntryDeviceCurrent()=>!exiting && selected!=null &&
    deviceConnectionSelection.GetSelectedIfVersion(entrySelectionVersion) is { } now &&
    now.Transport==selected.Transport && now.TransportId==selected.TransportId;
   var box=new StackPanel();var state=Text("",13,muted);state.Margin=new Thickness(0,0,0,10);
   var search=new TextBox{Margin=new Thickness(0,0,0,10),Padding=new Thickness(10),IsEnabled=false};System.Windows.Automation.AutomationProperties.SetName(search,"搜索应用名称或包名");box.Children.Add(search);box.Children.Add(state);
   var imeMode=new CheckBox{Content="中文输入增强（独立测试客户端）",Foreground=fg,IsChecked=false,IsEnabled=Wea.Fluent.ApplicationLaunch.ImeTestAvailable,Visibility=Wea.Fluent.ApplicationLaunch.TestEnabled?Visibility.Visible:Visibility.Collapsed,Margin=new Thickness(0,0,0,10),ToolTip="仅测试构建可用。提交非 ASCII 文本时可能通过 scrcpy 覆盖手机剪贴板；关闭自动同步不会消除该副作用，也不会修改系统输入法。"};System.Windows.Automation.AutomationProperties.SetName(imeMode,"中文输入增强测试");box.Children.Add(imeMode);
   var list=new ListBox{MinHeight=180,MaxHeight=380,Background=panel,Foreground=fg,BorderThickness=new Thickness(0)};box.Children.Add(list);
   var button=Btn("刷新应用列表");button.HorizontalAlignment=HorizontalAlignment.Left;box.Children.Add(button);content.Children.Add(Card(box));var sharedPublicBus=GetMqttPublicBusSession();
   List<AppEntry> items=new List<AppEntry>();
   Action filter=null,loadPackages=null;
   var packageView=AddPackageManagement(box,selected,()=>box.IsVisible&&IsEntryDeviceCurrent(),()=>loadPackages?.Invoke(),()=>filter?.Invoke());
   filter=delegate{list.Items.Clear();string term=search.Text.Trim();foreach(var item in packageView.Items(items)){if(!item.Matches(term))continue;var row=new Grid{Margin=new Thickness(0,2,0,2)};row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});row.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});ImageSource source=null;if(item.IconPng!=null){try{using(var data=new MemoryStream(item.IconPng)){var bitmap=new BitmapImage();bitmap.BeginInit();bitmap.CacheOption=BitmapCacheOption.OnLoad;bitmap.DecodePixelWidth=48;bitmap.StreamSource=data;bitmap.EndInit();bitmap.Freeze();source=bitmap;}}catch(Exception){}}var details=new StackPanel{Orientation=Orientation.Horizontal};if(source!=null){var img=new Image{Source=source,Width=36,Height=36,Margin=new Thickness(0,0,12,0)};System.Windows.Automation.AutomationProperties.SetName(img,"应用图标");details.Children.Add(img);}else{var fallback=Text("▣",24,muted);fallback.Width=48;details.Children.Add(fallback);}var labels=new StackPanel{VerticalAlignment=VerticalAlignment.Center};labels.Children.Add(Text(item.Label,14,fg));if(item.Label!=item.Package)labels.Children.Add(Text(item.Package,12,muted));details.Children.Add(labels);row.Children.Add(details);var launch=Btn("\u542F\u52A8\u72EC\u7ACB\u7A97\u53E3");launch.Margin=new Thickness(12,0,0,0);
   bool CanOffer()=>IsEntryDeviceCurrent()&&!cardPinLaunching&&!packageManagementBusy&&item.HasLauncher==true&&MatchConnectedAppTarget(selected)!=null;
   var appMenu=new ContextMenu();
   var addHome=new MenuItem{Header="\u6DFB\u52A0\u5230\u4E3B\u5C4F"};
   var layoutChoice=new AppToggleMenuItem("\u81EA\u9002\u5E94\u6392\u7248");
   var sendWindows=new MenuItem { Header="发送快捷方式到 Windows…" };
   var audioForwarding=new AppToggleMenuItem("\u97F3\u9891\u8F6C\u53D1"){
    ToolTip="\u4EC5\u5BF9\u8FD9\u53F0\u8BBE\u5907\u4E0A\u7684\u8FD9\u4E2A App \u751F\u6548\uFF0C\u91CD\u5F00\u7A97\u53E3\u540E\u751F\u6548"};
   appMenu.Items.Add(addHome);appMenu.Items.Add(layoutChoice);appMenu.Items.Add(audioForwarding);appMenu.Items.Add(sendWindows);
   audioForwarding.Click+=(_,_)=>{
    var target=MenuTarget();if(target==null)return;
    state.Visibility=Visibility.Visible;
    try{
     bool enabled=!pinStore.IsAudioForwardingEnabled(target.DeviceId,item.Package);
     pinStore.SetAudioForwarding(target.DeviceId,item.Package,enabled);
     audioForwarding.SetActive(enabled);
     state.Foreground=fg;state.Text="\u97F3\u9891\u8BBE\u7F6E\u5DF2\u4FDD\u5B58\uFF0C\u91CD\u5F00\u7A97\u53E3\u540E\u751F\u6548\u3002";
    }catch(Exception){
     state.Foreground=orange;state.Text="\u672A\u80FD\u4FDD\u5B58\u97F3\u9891\u8BBE\u7F6E\u3002";
    }
   };
   sendWindows.Click+=(_,_)=>{
    var target=MenuTarget();
    if(target==null)return;
    try{
     string path=SendWindowsAppShortcut(target,item,()=>target==MenuTarget());
     if(path!=null){state.Visibility=Visibility.Visible;state.Foreground=fg;state.Text="快捷方式已保存："+path;}
    }catch(Exception){state.Visibility=Visibility.Visible;state.Foreground=orange;state.Text="未能保存快捷方式；请检查目标文件夹是否可写。";}
   };
   row.Background=Brushes.Transparent;row.ContextMenu=appMenu;
   CardNotificationTarget MenuTarget()=>item.HasLauncher==true&&DeviceCardPins.IsPackage(item.Package)&&box.IsVisible&&row.IsVisible&&
    IsEntryDeviceCurrent()?MatchConnectedAppTarget(selected):null;
   appMenu.Opened+=(_,_)=>{
    var target=MenuTarget();addHome.IsEnabled=layoutChoice.IsEnabled=false;sendWindows.IsEnabled=target!=null;
    addHome.Header="\u6DFB\u52A0\u5230\u4E3B\u5C4F";
    audioForwarding.IsEnabled=false;audioForwarding.SetActive(false);layoutChoice.SetActive(false);
    if(target==null)return;
    try{
     audioForwarding.SetActive(pinStore.IsAudioForwardingEnabled(target.DeviceId,item.Package));
     audioForwarding.IsEnabled=true;
    }catch(Exception){}
    try{
     bool pinned=pinStore.Load(target.DeviceId).Contains(item.Package,StringComparer.Ordinal);
     addHome.IsEnabled=!pinned;
     if(pinned)addHome.Header="\u5DF2\u6DFB\u52A0\u5230\u4E3B\u5C4F";
    }catch(Exception){}
    try{
     bool active=pinStore.IsAdaptive(target.DeviceId,item.Package);
     layoutChoice.SetActive(active);
     layoutChoice.IsEnabled=true;
    }catch(Exception){}
   };
   addHome.Click+=(_,_)=>{
    var target=MenuTarget();if(target==null)return;
    try{
     pinStore.Pin(target.DeviceId,item.Package);state.Visibility=Visibility.Visible;state.Foreground=fg;state.Text="\u5DF2\u6DFB\u52A0\u5230\u4E3B\u5C4F\uFF1A"+item.Label;
    }catch(Exception){state.Foreground=orange;state.Text="\u672A\u80FD\u4FDD\u5B58\u4E3B\u5C4F\u5FEB\u6377\u65B9\u5F0F\uFF0C\u8BF7\u68C0\u67E5\u672C\u5730\u914D\u7F6E";}
   };
   layoutChoice.Click+=(_,_)=>{
    var target=MenuTarget();if(target==null)return;
    state.Visibility=Visibility.Visible;
    try{
     bool enabled=!pinStore.IsAdaptive(target.DeviceId,item.Package);
     pinStore.SetAdaptive(target.DeviceId,item.Package,enabled);
     layoutChoice.SetActive(enabled);
     state.Foreground=fg;state.Text=enabled?"\u5DF2\u542F\u7528\u81EA\u9002\u5E94\u6392\u7248\uFF0C\u91CD\u65B0\u542F\u52A8 APP \u540E\u751F\u6548":
       "\u5DF2\u5173\u95ED\u81EA\u9002\u5E94\u6392\u7248\uFF0C\u91CD\u65B0\u542F\u52A8 APP \u540E\u751F\u6548";
    }catch(Exception){state.Foreground=orange;state.Text="\u672A\u80FD\u4FDD\u5B58\u6392\u7248\u9996\u9009";}
   };
   packageView.Bind(appMenu,item,row);
   launch.IsEnabled=CanOffer();
   launch.ToolTip=launch.IsEnabled?"\u542F\u52A8\u524D\u91CD\u65B0\u6838\u5BF9\u8BBE\u5907\u548C\u5E94\u7528":"\u8BF7\u786E\u8BA4\u624B\u673A\u5DF2\u914D\u5BF9\u8FDE\u63A5\u4E14\u5E94\u7528\u53EF\u542F\u52A8";
   launch.Click+=async (o,e)=>{
    var target=MatchConnectedAppTarget(selected);
    int requestGeneration=generation;
    bool StillSelected()=>target!=null&&target==MatchConnectedAppTarget(selected)&&IsEntryDeviceCurrent()&&requestGeneration==generation&&box.IsVisible;
    if(target==null||!CanOffer()||!StillSelected())return;
    bool useTestIme=imeMode.IsChecked==true&&Wea.Fluent.ApplicationLaunch.ImeTestAvailable;
    cardPinLaunching=true;launch.IsEnabled=false;state.Visibility=Visibility.Visible;state.Foreground=muted;state.Text="\u6B63\u5728\u6838\u5BF9\u8BBE\u5907\u548C\u5E94\u7528\u2026";
    try {
     if(useTestIme){
      var command=LaunchCommand.Parse(new[]{"launch","--serial",target.Transport,"--package",item.Package,"--ime"});
      await System.Threading.Tasks.Task.Run(()=>Wea.Fluent.ApplicationLaunch.Start(command,()=>IsConfirmedLaunchTarget(target)&&Dispatcher.Invoke(StillSelected)));
          }else {
      bool requestedAdaptive=false;
      try { requestedAdaptive=pinStore.IsAdaptive(target.DeviceId,item.Package); } catch(Exception) {}
      bool startedAdaptive=await StartConfirmedAppAsync(target,item.Package,StillSelected,requestedAdaptive);
      if(requestedAdaptive&&!startedAdaptive){
       if(StillSelected()){state.Foreground=orange;state.Text="\u81EA\u9002\u5E94\u53C2\u6570\u4E0D\u53EF\u7528\uFF0C\u5DF2\u6309\u624B\u673A\u5E03\u5C40\u542F\u52A8\u3002";}
       return;
      }
     }
     if(StillSelected()){state.Foreground=fg;state.Text="\u5DF2\u63D0\u4EA4\u542F\u52A8\uFF0C\u8BF7\u67E5\u770B\u72EC\u7ACB\u7A97\u53E3\u3002";}
    }catch(Exception){
     if(StillSelected()){state.Foreground=orange;state.Text="\u672A\u80FD\u542F\u52A8\u3002\u8BF7\u786E\u8BA4\u624B\u673A\u5DF2\u8FDE\u63A5\uFF0C\u5E94\u7528\u4ECD\u5DF2\u5B89\u88C5\uFF0C\u4E14\u9A8C\u6536\u5305\u5DF2\u5B8C\u6574\u89E3\u538B\u3002";}
    }finally{cardPinLaunching=false;launch.IsEnabled=CanOffer();RenderCardPins();}
   };Grid.SetColumn(launch,1);row.Children.Add(launch);list.Items.Add(row);}};
   search.TextChanged+=(o,e)=>filter();
   loadPackages=delegate{
    int current=++generation;button.IsEnabled=false;search.IsEnabled=false;state.Visibility=Visibility.Visible;
    state.Foreground=muted;state.Text="正在读取应用列表…";items.Clear();filter();
    if(!IsEntryDeviceCurrent()){
     state.Foreground=orange;state.Text="未确认进入时的设备，请返回设备卡连接后再试。";return;
    }
    ThreadPool.QueueUserWorkItem(delegate
    {
     string message; List<AppEntry> result=null; string identityStatus=null;
     try
     {
      if(!Dispatcher.Invoke(IsEntryDeviceCurrent)||!TryGetConfirmedDeviceIdentity(selected,out Guid identity,out identityStatus))
       message="应用目录不可用；当前设备身份未通过 #15 核验，未请求 MQTT。 "+identityStatus;
      else
      {
       var identities=new DeviceIdentityRegistry(); identities.RestoreDevice(identity); identities.BindConfirmed(selected.Transport,identity);
       using(var coordinator=new AppMetadataCoordinator(sharedPublicBus,appMetadataCache))
       {
        var catalog=coordinator.LoadCatalogAsync(identities,selected.Transport,CancellationToken.None).GetAwaiter().GetResult();
        if(catalog==null) message="应用目录查询已取消或被更新结果取代。";
        else if(!catalog.IsAvailable) message="认证 MQTT 可启动应用目录不可用，且此设备没有有效的历史目录缓存。"+(String.IsNullOrWhiteSpace(catalog.ErrorMessage)?"":" "+catalog.ErrorMessage);
        else
        {
         var packages=catalog.Packages.ToList(); var metadata=catalog.Metadata;
         if(!catalog.IsCached)appAppearance.Save(identity,metadata);
         metadata=packages.ToDictionary(package=>package,package=>appAppearance.Get(identity,package,
          metadata!=null&&metadata.TryGetValue(package,out var found)?found:null),StringComparer.Ordinal);
         result=AppEntry.Map(packages,metadata).Where(item=>{AppMetadata value=null;if(metadata!=null)metadata.TryGetValue(item.Package,out value);return AppVisibility.Show(item.Package,value,false);}).ToList();
         var loaded=catalog.MetadataResult;
         if(catalog.IsCached) message="MQTT 目录查询失败；当前显示此设备上次成功的缓存候选目录 "+result.Count+" 项（"+catalog.CatalogStoredAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm")+"）。";
         else if(packages.Count==0) message="认证 MQTT 查询成功；Android 返回空的可启动应用目录。";
         else if(loaded!=null&&loaded.ProviderQueried&&loaded.HasPartialFailure) message="MQTT launcher 候选目录已更新；元数据仅部分批次成功，其余条目回退到包名/默认图标。当前显示 "+result.Count+" 项。";
         else if(loaded!=null&&loaded.ProviderQueried) message="已通过认证 MQTT 查询 launcher 候选目录及元数据；当前显示 "+result.Count+" 项。";
         else if(loaded!=null&&loaded.UsedCache) message="认证 MQTT launcher 候选目录已更新；名称/图标来自此设备的专属缓存。当前显示 "+result.Count+" 项。";
         else message="已取得 "+result.Count+" 个 MQTT launcher 候选；名称/图标暂不可用，显示包名和默认图标。";
         if(loaded!=null&&loaded.HasStaleCache)message+="部分元数据使用已过期的设备专属缓存。";
         if(loaded!=null&&loaded.Failure!=AppMetadataFailure.None)message+="元数据错误："+loaded.Failure+"。";
         if(loaded!=null&&loaded.FailedBatchCount>0)message+="失败批次："+loaded.FailedBatchCount+"。";
         if(loaded!=null&&loaded.MissingMetadataCount>0)message+="未返回元数据的候选仍保留为包名回退。";
         if(catalog.Failure!=AppMetadataFailure.None)message+="目录/元数据查询错误："+catalog.Failure+"。";
        }
       }
      }
     }
     catch(Exception ex){message="读取 MQTT 应用目录失败："+ex.GetBaseException().Message;}
     Dispatcher.BeginInvoke(new Action(delegate{if(current!=generation)return;if(!IsEntryDeviceCurrent()){state.Text="设备连接已变化，请返回设备卡后重试。";state.Foreground=orange;return;}state.Text=message;state.Foreground=result==null?orange:fg;items=result??new List<AppEntry>();search.IsEnabled=result!=null;button.IsEnabled=true;button.ToolTip=message;state.Visibility=result==null||result.Count==0?Visibility.Visible:Visibility.Collapsed;filter();}));
    });
   };
   button.Click+=(o,e)=>loadPackages();loadPackages();
  }
  bool TryGetConfirmedDeviceIdentity(AppDeviceChoice target,out Guid identity,out string message){identity=Guid.Empty;message=null;if(target==null){message="未选择设备。";return false;}try{var bindings=GetPortMappingManager().GetBoundDevices().Where(binding=>StringComparer.Ordinal.Equals(binding.Transport,target.Transport)).ToArray();if(bindings.Length!=1){message="当前 transport 没有唯一的 #15 已确认身份。";return false;}var discovered=AdbHostDiscovery.DiscoverRunningServer(3000);if(!GetPortMappingManager().TryResolveCurrentTransport(bindings[0].DeviceId,discovered,out string current)||!StringComparer.Ordinal.Equals(current,target.Transport)){message="当前 transport_id 与 #15 已确认身份不匹配。";return false;}var candidates=discovered.Where(device=>device!=null&&device.State=="device"&&StringComparer.Ordinal.Equals(device.Transport,target.Transport)).ToArray();if(candidates.Length!=1||String.IsNullOrWhiteSpace(target.TransportId)||!StringComparer.Ordinal.Equals(candidates[0].TransportId,target.TransportId)){message="应用页中的 transport_id 已变化；请刷新设备后重试。";return false;}identity=bindings[0].DeviceId;return true;}catch(Exception error){message="无法核验当前 #15 设备身份："+error.GetBaseException().Message;return false;}}
  bool IsCandidateBoundTarget(AppDeviceChoice target){if(target==null)return false;try{var selected=deviceConnectionSelection.SelectedDevice;return selected!=null&&selected.Transport==target.Transport&&selected.TransportId==target.TransportId&&GetPortMappingManager().GetBoundDevices().Any(binding=>binding.Transport==target.Transport);}catch(Exception){return false;}}
  bool IsCurrentConfirmedTarget(AppDeviceChoice target){if(!IsCandidateBoundTarget(target))return false;try{var discovered=AdbHostDiscovery.DiscoverRunningServer(3000);var manager=GetPortMappingManager();foreach(var profile in manager.GetDeviceProfiles())if(manager.TryResolveCurrentTransport(profile.DeviceId,discovered,out var resolved)&&resolved==target.Transport)return true;}catch(Exception){}return false;}
  async void DisconnectCardWireless(){
   var target=GetAuthenticatedCardTarget();
   if(target==null||readOnlyDeviceRefresh||!IsWirelessEndpoint(target.Transport))return;
   bool disconnected=false;
   try { disconnected=await DisconnectWirelessAsync(target.Transport,target.Epoch); }
   catch(Exception e) when(e is IOException||e is InvalidOperationException||e is ArgumentException||e is TimeoutException||e is System.Net.Sockets.SocketException){}
   if(!disconnected&&!exiting)MessageBox.Show(this,"未能确认当前无线 ADB 已断开；配对保留。","WEA",MessageBoxButton.OK,MessageBoxImage.Information);
  }
  async Task<bool> DisconnectWirelessAsync(string addr,string expectedEpoch=null){
   if(exiting||!IsWirelessEndpoint(addr)||Volatile.Read(ref manualPreparation)!=0)return false;
   bool MatchesEndpoint(string value)=>IsWirelessEndpoint(value)&&System.Net.IPEndPoint.Parse(value).Equals(System.Net.IPEndPoint.Parse(addr));
   if(wirelessResume is { } saved&&MatchesEndpoint(saved.Endpoint))ForgetWireless();
   Interlocked.Increment(ref manualPreparation);
   UpdateDeviceCard();
   try {
    activeUsbRecovery?.Cancel();
    for(int i=0;activeUsbRecovery!=null&&i<50;i++)await Task.Delay(100);
    if(activeUsbRecovery!=null||exiting)return false;
    var after=await Task.Run(()=>{
     var rows=AdbHostDiscovery.DiscoverRunningServer(800);
     var exact=rows.Where(d=>MatchesEndpoint(d.Transport)).Take(2).ToArray();
     if(exact.Length>1||(exact.Length==1&&expectedEpoch!=null&&exact[0].TransportId!=expectedEpoch))return null;
     if(exact.Length==1)_=AdbHostDiscovery.DisconnectNetwork(exact[0].Transport,3000);
     return AdbHostDiscovery.DiscoverRunningServer(800);
    });
    if(after==null||after.Any(d=>MatchesEndpoint(d.Transport)))return false;
    await RetireDisconnectedUsbAsync(after,()=>!exiting,CancellationToken.None);
    return true;
   } finally{
    Interlocked.Decrement(ref manualPreparation);
    if(!exiting)UpdateDeviceCard();
   }
  }
  async Task RecoverAfterExplicitNetworkConnectAsync(string address){
#if !WEA_Z2R_TEST && !WEA_FIRST_SETUP_TEST
   if(exiting||GetAuthenticatedCardTarget()!=null||RememberedCardBusy||rememberedCard==null&&wirelessResume==null)return;
   if(!IsWirelessEndpoint(address)&&System.Net.IPAddress.TryParse(address,out var ip)&&ip.AddressFamily==System.Net.Sockets.AddressFamily.InterNetwork)
    address+=":5555";
   if(!IsWirelessEndpoint(address))return;
   long version=deviceConnectionSelection.Version;
   try{
    var inventory=await Task.Run(()=>AdbHostDiscovery.DiscoverRunningServer(1000));
    var current=inventory.Where(d=>d!=null&&d.Transport==address&&d.State=="device").Take(2).ToArray();
    if(current.Length!=1||version!=deviceConnectionSelection.Version||GetAuthenticatedCardTarget()!=null)return;
    var chosen=deviceConnectionSelection.SelectedDevice;
    if(chosen!=null&&chosen.Transport!=address){
     // Never take over a selected connection which still exists, even if it is not authenticated yet.
     if(inventory.Any(d=>d.State=="device"&&d.Transport==chosen.Transport&&d.TransportId==chosen.TransportId))return;
     deviceConnectionSelection.Update(inventory,allowSingletonSelection:false);
    }
    await RecoverRememberedUsbAsync(true,current[0]);
   }catch(Exception e) when(e is IOException||e is InvalidOperationException||e is TimeoutException||e is System.Net.Sockets.SocketException){}
#else
   await Task.CompletedTask;
#endif
  }
  void AddNetwork(){
   var win=new Window{Title="添加网络 ADB 设备",Owner=this,Width=550,Height=490,MinWidth=500,MinHeight=460,Background=bg,Foreground=fg,FontFamily=FontFamily,WindowStartupLocation=WindowStartupLocation.CenterOwner};ApplyDarkTitleBar(win);
   var root=new StackPanel{Margin=new Thickness(24)};win.Content=new ScrollViewer{Content=root,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
   root.Children.Add(Text("添加网络设备",24,fg));root.Children.Add(new TextBlock{Text="无线调试请先输入配对地址和配对码。配对成功后，使用手机无线调试主页上的连接地址连接（端口可能不同）。",Foreground=muted,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,10,0,14)});
   var mode=new ComboBox{Margin=new Thickness(0,0,0,12),Padding=new Thickness(8),ItemsSource=new[]{"TCP/IP 直接连接","无线调试配对"},SelectedIndex=0};root.Children.Add(mode);
   root.Children.Add(Text("IP 地址和端口",14,fg));var endpoint=new TextBox{Margin=new Thickness(0,6,0,12),Padding=new Thickness(8),Text=""};root.Children.Add(endpoint);
   var currentEndpoint=deviceConnectionSelection.SelectedDevice?.Transport;
   if(IsWirelessEndpoint(currentEndpoint))endpoint.Text=currentEndpoint;
   else if(wirelessResume is { } lastWireless)endpoint.Text=lastWireless.Endpoint;
   var hint=Text("例如 192.168.1.10:5555；省略端口时 ADB 默认使用 5555。",12,muted);root.Children.Add(hint);
   var codeLabel=new TextBlock{Text="六位配对码",Foreground=fg,Margin=new Thickness(0,12,0,4),Visibility=Visibility.Collapsed};root.Children.Add(codeLabel);var code=new PasswordBox{Padding=new Thickness(8),MaxLength=6,Visibility=Visibility.Collapsed};root.Children.Add(code);
   var msg=new TextBlock{Foreground=orange,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,10,0,0)};root.Children.Add(msg);var submit=Btn("连接");submit.HorizontalAlignment=HorizontalAlignment.Left;root.Children.Add(submit);
   var disconnect=Btn("\u65AD\u5F00 TCP/IP");disconnect.HorizontalAlignment=HorizontalAlignment.Left;root.Children.Add(disconnect);
   disconnect.Click+=async (_,_)=>{
    string addr=endpoint.Text.Trim();
    if(mode.SelectedIndex!=0 || !IsWirelessEndpoint(addr) || Volatile.Read(ref manualPreparation)!=0 || !submit.IsEnabled){
     msg.Text="\u8BF7\u8F93\u5165 IP:\u7AEF\u53E3\uFF0C\u5E76\u7B49\u5F85\u6B63\u5728\u8FDB\u884C\u7684\u64CD\u4F5C\u3002";return;
    }
    disconnect.IsEnabled=false;submit.IsEnabled=false;mode.IsEnabled=false;
    try{
     bool noLongerOnline=await DisconnectWirelessAsync(addr);
     msg.Text=noLongerOnline?"已断开 TCP/IP；不会自动重连此地址。":"尚未确认已断开 TCP/IP。";
    }
    catch(Exception){msg.Text="断开请求未确认。";}
    finally{mode.IsEnabled=true;disconnect.IsEnabled=true;submit.IsEnabled=true;}
   };
   mode.SelectionChanged+=(o,e)=>{bool pair=mode.SelectedIndex==1;codeLabel.Visibility=code.Visibility=pair?Visibility.Visible:Visibility.Collapsed;hint.Text=pair?"请输入手机配对窗口显示的 IP:配对端口。":"例如 192.168.1.10:5555；省略端口时 ADB 默认使用 5555。";submit.Content=pair?"配对":"连接";msg.Text="";};
   submit.Click+=(o,e)=>{string addr=endpoint.Text.Trim();bool pair=mode.SelectedIndex==1;string secret=code.Password;code.Clear();if(pair && !addr.Contains(":")){msg.Text="无线配对需要输入 IP 和配对端口。";return;}submit.IsEnabled=false;mode.IsEnabled=false;msg.Text=pair?"正在配对…":"正在连接…";
    ThreadPool.QueueUserWorkItem(delegate{string message;bool success=false;try{AdbServerAvailability.EnsureReady(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"platform-tools","adb.exe"));string output=(pair?AdbHostDiscovery.PairWireless(addr,secret,15000):AdbHostDiscovery.ConnectNetwork(addr,15000)).Trim();success=pair?output.IndexOf("Successfully paired",StringComparison.OrdinalIgnoreCase)>=0:(output.StartsWith("connected to ",StringComparison.OrdinalIgnoreCase)||output.StartsWith("already connected to ",StringComparison.OrdinalIgnoreCase));message=output.Length==0?"ADB 未返回结果，请检查设备和地址。":output;if(success&&pair)message+="\n配对成功后请切换到直接连接，输入无线调试主页显示的连接地址和端口。";}catch(Exception ex){message=ex.Message;}win.Dispatcher.BeginInvoke(new Action(async delegate{if(!win.IsVisible)return;msg.Text=message;msg.Foreground=success?green:orange;submit.IsEnabled=true;mode.IsEnabled=true;if(success&&!pair){await RecoverAfterExplicitNetworkConnectAsync(addr);if(deviceCard==null) ShowPage(HomePage);else Refresh();}}));});
   };win.ShowDialog();
  }

 }
}
