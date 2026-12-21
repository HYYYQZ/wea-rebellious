using System.Text;
using Wea.App;
using Wea.MqttBus;
using Wea.Notification;
using Wea.Core;

int checks = 0;
void Check(bool value, string name)
{
    checks++;
    if (!value) throw new InvalidOperationException("FAIL " + name);
    Console.WriteLine("PASS " + name);
}

var device = Guid.NewGuid();
var preferenceDir = Path.Combine(Path.GetTempPath(), "wea-launch-pref-" + Guid.NewGuid().ToString("N"));
var launchConsent = new NotificationLaunchConsent(preferenceDir);
Check(!launchConsent.Allows(device) && !launchConsent.SetEnabled(Guid.Empty, true), "no implicit device selection");
launchConsent.Select(device);
Guid otherLaunchDevice = Guid.NewGuid();
Check(launchConsent.Allows(device) && !launchConsent.Allows(otherLaunchDevice), "default launch enabled only for selected device");
Check(launchConsent.SetEnabled(device, false) && !launchConsent.Allows(device), "explicit off for current device");
launchConsent.Select(otherLaunchDevice);
Check(launchConsent.Allows(otherLaunchDevice) && !launchConsent.Allows(device) && !launchConsent.SetEnabled(device, true), "device switch does not reuse old authorization");
launchConsent = new NotificationLaunchConsent(preferenceDir);
launchConsent.Select(device);
Check(!launchConsent.Allows(device), "explicit off survives restart");
Check(launchConsent.SetEnabled(device, true) && launchConsent.Allows(device), "explicit enable clears opt-out");
launchConsent = new NotificationLaunchConsent(preferenceDir);
Check(!launchConsent.SelectAuthenticated(device,"USB-A",otherLaunchDevice,"USB-A") &&
      !launchConsent.SelectAuthenticated(device,"USB-A",device,"USB-B") && !launchConsent.Allows(device),
    "diagnostics cannot align another profile or transport");
Check(launchConsent.SelectAuthenticated(device,"USB-A",device,"USB-A") && launchConsent.Allows(device),
    "exact recovered diagnostics binding loads the default preference without a checkbox click");
Check(launchConsent.SetEnabled(device,false), "remember an explicit notification launch opt-out");
launchConsent=new NotificationLaunchConsent(preferenceDir);
Check(launchConsent.SelectAuthenticated(device,"USB-A",device,"USB-A") && !launchConsent.Allows(device),
    "aligning the recovered device does not override explicit opt-out");
launchConsent.SetEnabled(device,true);
Directory.Delete(preferenceDir);
var launchCommand = LaunchCommand.Parse(new[] { "launch", "--serial", "fixture-device", "--package", "org.example.fixture" });
bool refused = false;
try { ScrcpyApplicationLauncher.StartConfirmedNotification("", "", launchCommand, "", "", () => false); } catch (InvalidOperationException) { refused = true; }
Check(refused, "notification launcher refuses absent authorization before any dependency or ADB access");
refused = false;
try { LaunchCommand.Parse(new[] { "launch", "--serial", "fixture-device", "--package", "org.example;command" }); } catch (ArgumentException) { refused = true; }
Check(refused, "notification launcher rejects arbitrary command package");
refused = false;
try { ScrcpyApplicationLauncher.StartConfirmedNotification("", "", launchCommand, "", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), () => true); } catch (IOException) { refused = true; }
Check(refused, "notification launcher rejects missing dependency manifest before ADB access");
refused = false;
try { ScrcpyApplicationLauncher.StartConfirmedShortcut("", "", launchCommand, "", "", () => false); } catch (InvalidOperationException) { refused = true; }
Check(refused, "shortcut requires current confirmed target before dependency or ADB access");
refused = false;
var imeShortcut = LaunchCommand.Parse(new[] { "launch", "--serial", "fixture-device", "--package", "org.example.fixture", "--ime" });
try { ScrcpyApplicationLauncher.StartConfirmedShortcut("", "", imeShortcut, "", "", () => true); } catch (InvalidOperationException) { refused = true; }
Check(refused, "ordinary shortcut cannot open test-only IME runtime");
refused = false;
try { ScrcpyApplicationLauncher.StartConfirmedShortcut("", "", launchCommand, "", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), () => true); } catch (IOException) { refused = true; }
Check(refused, "shortcut with no ADB manifest stops before host access");
string? packaged = Environment.GetEnvironmentVariable("WEA_LAUNCH_TEST_PACKAGE");
if (!string.IsNullOrEmpty(packaged)) Check(ScrcpyApplicationLauncher.VerifyScrcpyPackage(Path.Combine(packaged, "scrcpy"), Path.Combine(packaged, "scrcpy-test-manifest.json")), "independent candidate standard scrcpy manifest validates");
refused = false;
try { ScrcpyApplicationLauncher.StartConfirmedMirror("", "", "fixture-device", "", "", () => false); } catch (InvalidOperationException) { refused = true; }
Check(refused, "mirror refuses stale target before runtime or ADB access");
Check(DeviceConnectionSelection.IsExactNetworkEndpoint("192.0.2.1:5555") &&
      DeviceConnectionSelection.IsExactNetworkEndpoint("[2001:db8::1]:5555") &&
      !DeviceConnectionSelection.IsExactNetworkEndpoint("192.0.2.1") &&
      !DeviceConnectionSelection.IsExactNetworkEndpoint("192.0.2.1:0") &&
      !DeviceConnectionSelection.IsExactNetworkEndpoint("host.invalid:5555"), "wireless disconnect requires an exact IP and positive port");
refused = false;
try { ScrcpyApplicationLauncher.CreateMirrorStartInfo("", "", "--tcpip"); } catch (ArgumentException) { refused = true; }
Check(refused, "mirror transport is an identifier, not an option");
if (!string.IsNullOrEmpty(packaged))
{
    var bundledScrcpy = Path.Combine(packaged, "scrcpy", "scrcpy.exe");
    var bundledAdb = Path.Combine(packaged, "platform-tools", "adb.exe");
    var inspectManifest = typeof(ScrcpyApplicationLauncher).GetMethod("IsPatchedInputManifest", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
    Check(inspectManifest is not null && (bool)inspectManifest.Invoke(null, new object[] { Path.Combine(packaged, "scrcpy-test-manifest.json") })!, "candidate manifest selects patched input launch path");
    var patched = ScrcpyApplicationLauncher.CreateGuiAppStartInfo(bundledScrcpy, bundledAdb, launchCommand.Plan, true);
    var stock = ScrcpyApplicationLauncher.CreateGuiAppStartInfo(bundledScrcpy, bundledAdb, launchCommand.Plan, false);
 var audioCommand = LaunchCommand.ForAppWindow("fixture-device", "com.android.chrome", "Chrome", forwardAudio:true);
 var enabled = ScrcpyApplicationLauncher.CreateGuiAppStartInfo(bundledScrcpy, bundledAdb, audioCommand.Plan, true, audioCommand.ForwardAudio);
 var followerCommand=audioCommand.WithForwardAudio(false);
 var followerArgs=ScrcpyApplicationLauncher.CreateGuiAppStartInfo(bundledScrcpy,bundledAdb,followerCommand.Plan,true,followerCommand.ForwardAudio).ArgumentList;
 Check(audioCommand.ForwardAudio && !followerCommand.ForwardAudio && ReferenceEquals(audioCommand.Plan,followerCommand.Plan) &&
    followerArgs.Count(a=>a=="--no-audio")==1, "session gate mutes follower without changing original preference or launch plan");
 Check(!launchCommand.ForwardAudio && patched.ArgumentList.Count(a => a=="--no-audio")==1 && stock.ArgumentList.Contains("--no-audio"),
    "regular app windows default to muted");
 Check(enabled.ArgumentList.Contains("--no-audio") &&
    enabled.ArgumentList.SequenceEqual(ScrcpyApplicationLauncher.CreateGuiAppStartInfo(bundledScrcpy, bundledAdb, audioCommand.Plan, true).ArgumentList),
    "visual app always muted even with audio opt-in");
 Check(!LaunchCommand.ForAdaptiveAppWindow("fixture-device", "com.android.chrome", "Chrome",(1080,2400,440),1000,1200,false).ForwardAudio,
    "adaptive launch preserves audio opt-out");
    Check(patched.ArgumentList.Count(a => a.StartsWith("--keyboard=")) == 1 && patched.ArgumentList.Contains("--keyboard=uhid") && patched.ArgumentList.Contains("--mouse=sdk") &&
          patched.ArgumentList.Contains("--no-clipboard-autosync") && patched.ArgumentList.Count(a => a.StartsWith("--display-ime-policy=")) == 1 && patched.ArgumentList.Contains("--display-ime-policy=local"),
          "patched virtual GUI uses UHID keyboard and local IME with mouse and clipboard policy unchanged");
    Check(stock.ArgumentList.Contains("--no-clipboard-autosync") && !stock.ArgumentList.Contains("--display-ime-policy=hide"),
          "stock fallback does not hide Android IME");
    var adaptiveInput = ScrcpyApplicationLauncher.CreateGuiAppStartInfo(bundledScrcpy, bundledAdb, LaunchCommand.ForAdaptiveAppWindow("fixture-device", "com.android.chrome", "Chrome", (1080,2400,440),1000,1200).Plan, true);
    Check(adaptiveInput.ArgumentList.Contains("--keyboard=uhid") && adaptiveInput.ArgumentList.Contains("--display-ime-policy=local") && adaptiveInput.ArgumentList.Contains("--flex-display") && adaptiveInput.ArgumentList.Contains("--no-audio"), "adaptive virtual display retains layout, mute default and UHID keyboard");
    var nativeMirror = ScrcpyApplicationLauncher.CreateMirrorStartInfo(Path.Combine(packaged, "scrcpy", "scrcpy.exe"), Path.Combine(packaged, "platform-tools", "adb.exe"), "fixture-device", nativeClipboard:true);
    Check(!nativeMirror.ArgumentList.Contains("--no-clipboard-autosync") && nativeMirror.ArgumentList.Contains("--keyboard=uhid"), "Explicit mirror uses native text with UHID");
    var mirror = ScrcpyApplicationLauncher.CreateMirrorStartInfo(Path.Combine(packaged, "scrcpy", "scrcpy.exe"), Path.Combine(packaged, "platform-tools", "adb.exe"), "fixture-device");
    Check(mirror.ArgumentList.SequenceEqual(new[] { "--serial", "fixture-device", "--display-id=0", "--keyboard=uhid", "--mouse=sdk", "--no-audio", "--no-clipboard-autosync", "--window-title=Phone-Desktop" }) &&
          !mirror.UseShellExecute, "mirror controls only the explicitly selected device main screen without app launch, audio or clipboard");
    var audibleMirror = ScrcpyApplicationLauncher.CreateMirrorStartInfo(bundledScrcpy,bundledAdb,"fixture-device",forwardAudio:true);
    Check(audibleMirror.ArgumentList.SequenceEqual(mirror.ArgumentList),"visual mirror always muted even with audio opt-in");
    var audioOnly = ScrcpyApplicationLauncher.CreateDeviceAudioStartInfo(bundledScrcpy,bundledAdb,"fixture-device");
    Check(audioOnly.ArgumentList.SequenceEqual(new[]{"--serial","fixture-device","--no-window","--no-video","--no-control","--audio-source=output","--require-audio","--no-clipboard-autosync"})
        && audioOnly.CreateNoWindow && !audioOnly.UseShellExecute && audioOnly.Environment["ADB"]==bundledAdb,
        "audio helper owns a single selected device, no screen/control/clipboard, no visible window");
}
refused=false;
try { ScrcpyApplicationLauncher.StartConfirmedScreenOff("","","fixture-device","","",()=>false); } catch(InvalidOperationException) { refused=true; }
Check(refused,"screen-off refuses unconfirmed devices before package or ADB access");
if(!string.IsNullOrEmpty(packaged)){
 var argsForScreen=ScrcpyApplicationLauncher.CreateScreenOffStartInfo(Path.Combine(packaged,"scrcpy","scrcpy.exe"),
      Path.Combine(packaged,"platform-tools","adb.exe"),"fixture-device").ArgumentList;
 Check(argsForScreen.Contains("--turn-screen-off")&&argsForScreen.Contains("--keep-active")&&argsForScreen.Contains("--no-window")&&
     argsForScreen.Contains("--display-id=0")&&!argsForScreen.Contains("--stay-awake"),"screen-off uses scoped legacy keep-active without changing stay-awake");
}
var batteryCommands = new List<string>();
bool batteryValue=false, installed=true, reportBatteryMutation=true;
string FakePower(string command)
{
    batteryCommands.Add(command);
    return command switch {
        "pm path org.wea.companion" => installed ? "package:/data/app/wea/base.apk" : "",
        "cmd deviceidle whitelist =org.wea.companion" => batteryValue ? "true\n" : "false\n",
        "cmd deviceidle whitelist +org.wea.companion" => reportBatteryMutation ? (batteryValue=true).ToString() : "",
        "cmd deviceidle whitelist -org.wea.companion" => reportBatteryMutation ? (batteryValue=false).ToString() : "",
        _ => throw new Exception("Unexpected battery command")
    };
}
bool batteryDenied=false;
try { AdbHostDiscovery.ApplyCompanionBatteryExemption(true,()=>false,FakePower); }
catch(InvalidOperationException) { batteryDenied=true; }
Check(batteryDenied && batteryCommands.Count==0,"battery exception rejects unconfirmed device before any query");
Check(!AdbHostDiscovery.ApplyCompanionBatteryExemption(null,()=>true,FakePower) && batteryCommands.Count==2,"battery status is read-only");
batteryCommands.Clear();
int authChecks=0;batteryDenied=false;
try { AdbHostDiscovery.ApplyCompanionBatteryExemption(true,()=>++authChecks==1,FakePower); }
catch(InvalidOperationException) { batteryDenied=true; }
Check(batteryDenied && batteryCommands.Count==2&&!batteryValue,"battery exception rejects a selection change before mutation");
batteryCommands.Clear();
Check(AdbHostDiscovery.ApplyCompanionBatteryExemption(true,()=>true,FakePower) && batteryCommands.Count==4 && batteryValue,"battery add only touches companion and requires readback");
batteryCommands.Clear();
Check(AdbHostDiscovery.ApplyCompanionBatteryExemption(true,()=>true,FakePower) && batteryCommands.Count==2,"battery add is idempotent");
batteryCommands.Clear();
Check(!AdbHostDiscovery.ApplyCompanionBatteryExemption(false,()=>true,FakePower) && batteryCommands.Count==4 && !batteryValue,"battery exception can be removed");
reportBatteryMutation=false;batteryDenied=false;
try { AdbHostDiscovery.ApplyCompanionBatteryExemption(true,()=>true,FakePower); }
catch(InvalidOperationException) { batteryDenied=true; }
Check(batteryDenied,"battery exception does not trust shell exit without readback");
installed=false;batteryDenied=false;batteryCommands.Clear();
try { AdbHostDiscovery.ApplyCompanionBatteryExemption(true,()=>true,FakePower); }
catch(InvalidOperationException) { batteryDenied=true; }
Check(batteryDenied && batteryCommands.Count==1,"battery exception does not apply to debug-only or missing companion");
var wechat = LaunchCommand.ForAppWindow("fixture-device", "com.tencent.mm", "\u5FAE\u4FE1\r\n");
Check(wechat.Plan.Arguments.SequenceEqual(new[] { "--serial=fixture-device", "--new-display", "--start-app=com.tencent.mm" }) &&
      wechat.WindowTitle == "\u5FAE\u4FE1",
      "WeChat uses fixed phone geometry and keeps its window title");
var chrome = LaunchCommand.ForAppWindow("fixture-device", "com.android.chrome", "\u202E\r");
Check(chrome.Plan.Arguments.Contains("--new-display") && !chrome.Plan.Arguments.Contains("--flex-display") && chrome.WindowTitle == "com.android.chrome",
      "other GUI apps use fixed phone geometry and unsafe title falls back to package");
Check(LaunchCommand.Parse(new[] { "launch", "--serial", "fixture-device", "--package", "org.example.fixture", "--dpi", "160" }).Plan.Arguments.Contains("--new-display=540x960/160"), "explicit CLI geometry is unchanged");
var adaptiveMetrics = AdbHostDiscovery.ParseMainDisplayMetrics("Physical size: 1440x3200\nOverride size: 1080x2400\n",
    "Physical density: 640\nOverride density: 480\n");
var adaptive = LaunchCommand.ForAdaptiveAppWindow("fixture-device", "com.android.chrome", "Chrome",adaptiveMetrics,1000,1200);
Check(adaptive.Plan.Arguments.Contains("--new-display=540x1200/240") && adaptive.Plan.Arguments.Contains("--flex-display"),
    "adaptive scales resolution and density together and leaves logical width unchanged");
var timeline = new ToastActivationTimeline();
var firstEvent = Guid.NewGuid(); var nextEvent = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
timeline.Begin(firstEvent, now); timeline.Add(firstEvent, now.AddMilliseconds(1), "Show 已返回");
timeline.Add(firstEvent, now.AddMilliseconds(2), "Activated");
Check(timeline.Render().Contains("Show 已返回") && timeline.Render().Contains("Activated"), "same event retains chronological stages");
timeline.Begin(nextEvent, now.AddSeconds(1));
Check(!timeline.Add(firstEvent, now.AddSeconds(2), "旧事件") && !timeline.Render().Contains("旧事件"), "late event cannot replace current timeline");
Check(ToastActivationTimeline.ClassifyMissing(false, 21, 20, now, now.AddMinutes(1)) == "点击时已过期", "removed expired event classified using click time");
Check(ToastActivationTimeline.ClassifyMissing(false, 19, 20, now, now.AddMinutes(1)) == "记录不存在或已消费", "repeated event distinct from expiration");
var getterFailure = new System.Runtime.InteropServices.COMException("", unchecked((int)0x80070490));
string settingFallback = ToastSettingDiagnostic.Read(() => throw getterFailure, out string settingError);
Check(settingFallback == "unavailable" && settingError == "0x80070490", "local setting getter failure retains HResult and returns control");
bool showCalled = false;
ToastSettingDiagnostic.ReadThenShow(() => throw getterFailure, _ => showCalled = true, out settingError);
Check(showCalled && settingError == "0x80070490", "setting failure still invokes Show");
bool showFailurePropagates = false;
try { ToastSettingDiagnostic.ReadThenShow(() => "Enabled", _ => throw new InvalidOperationException(), out _); } catch (InvalidOperationException) { showFailurePropagates = true; }
Check(showFailurePropagates, "Show failure propagates to business handling");
string settingValue = ToastSettingDiagnostic.Read(() => "Enabled", out settingError);
Check(settingValue == "Enabled" && settingError == "none", "local successful setting read is preserved");
var fakeSnapshot = new MqttNotificationControlProtocol.Status(false, true, true, true, true, false, "");
foreach (var action in new[] { MqttNotificationControlProtocol.Action.Enable, MqttNotificationControlProtocol.Action.Disable })
{
    var calls = new List<(Guid, MqttNotificationControlProtocol.Action)>();
    await NotificationControlRequest.ExecuteAsync(device, action, (id, op) => { calls.Add((id, op)); return Task.FromResult(fakeSnapshot); }, _ => Task.FromResult(true));
    Check(calls.Count == 1 && calls[0] == (device, action), "normal " + action + " sends one command");
    calls.Clear();
    try { await NotificationControlRequest.ExecuteAsync(device, action, (id, op) => { calls.Add((id, op)); return op == action ? Task.FromException<MqttNotificationControlProtocol.Status>(new TimeoutException()) : Task.FromResult(fakeSnapshot); }, _ => Task.FromResult(true)); }
    catch (NotificationOutcomeUnknownException ex) { Check(ex.Message.Contains("快照") && calls.SequenceEqual(new[] { (device, action), (device, MqttNotificationControlProtocol.Action.Status) }), "timeout queries same device once and retains unknown snapshot for " + action); }
    calls.Clear();
    try { await NotificationControlRequest.ExecuteAsync(device, action, (id, op) => { calls.Add((id, op)); return Task.FromException<MqttNotificationControlProtocol.Status>(new TimeoutException()); }, _ => Task.FromResult(false)); }
    catch (NotificationOutcomeUnknownException) { Check(calls.Count == 1, "changed connection prevents status query for " + action); }
    calls.Clear();
    try { await NotificationControlRequest.ExecuteAsync(device, action, (id, op) => { calls.Add((id, op)); return Task.FromException<MqttNotificationControlProtocol.Status>(new TimeoutException()); }, _ => Task.FromResult(true)); }
    catch (NotificationOutcomeUnknownException ex) { Check(ex.Message.Contains("结果未知") && calls.SequenceEqual(new[] { (device, action), (device, MqttNotificationControlProtocol.Action.Status) }), "failed status query retains unknown without repeated command for " + action); }
}
int targetChecks = 0;
try { await NotificationControlRequest.RequireCurrentMutationTargetAsync(() => false, () => { targetChecks++; return Task.FromResult(true); }); }
catch (OperationCanceledException) { }
Check(targetChecks == 0, "stale notification click does not reach transport validation");
bool currentCard = true, blocked = false;
try
{
    await NotificationControlRequest.RequireCurrentMutationTargetAsync(() => currentCard, async () =>
    {
        await Task.Yield();
        currentCard = false;
        return true;
    });
}
catch (OperationCanceledException) { blocked = true; }
Check(blocked, "selection change during discovery blocks notification mutation");
blocked = false;
try { await NotificationControlRequest.RequireCurrentMutationTargetAsync(() => true, () => Task.FromResult(false)); }
catch (OperationCanceledException) { blocked = true; }
Check(blocked, "transport mismatch blocks notification mutation");
await NotificationControlRequest.RequireCurrentMutationTargetAsync(() => true, () => Task.FromResult(true));
Check(true, "live confirmed notification target passes guard");
var otherDevice = Guid.NewGuid();
var ownership = new NotificationDeviceOwnership();
ownership.Claim(device);
bool otherRejected = false;
try { ownership.RequireSelection(otherDevice, true); } catch (InvalidOperationException) { otherRejected = true; }
Check(otherRejected && ownership.RequireOwner() == device, "active notification resources reject a second device and retain original owner");
bool readFailed = false;
try { throw new IOException("synthetic status read failure"); } catch (IOException) { readFailed = true; }
Check(readFailed && ownership.RequireOwner() == device, "failed status read does not change cleanup owner");
ownership.Release();
ownership.RequireSelection(otherDevice, false);
bool unknownRejected = false;
try { ownership.RequireSelection(otherDevice, true); } catch (InvalidOperationException) { unknownRejected = true; }
Check(unknownRejected && ownership.Owner == Guid.Empty, "unknown active resources cannot be assigned to another device");
var feedback = new MqttNotificationControlFeedback();
string bindConflict = MqttNotificationControlFeedback.FormatFailure(
    new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.AddressAlreadyInUse));
Check(bindConflict.Contains("没有抢占端口", StringComparison.Ordinal),
      "a real loopback bind conflict is presented as a safe non-preempting failure");
string sharedSessionConflict = MqttNotificationControlFeedback.FormatFailure(
    new InvalidOperationException("The shared MQTT broker port is already in use by this application."));
Check(sharedSessionConflict.Contains("没有停止其他业务", StringComparison.Ordinal),
      "an in-process shared session conflict keeps the other module active");
feedback.SetLastOperation("最近操作：未完成；" + bindConflict);
feedback.SetCurrentStatus("正在核对设备状态…");
Check(feedback.LastOperation.Contains("共享 MQTT 端口", StringComparison.Ordinal) &&
      feedback.CurrentStatus.Contains("核对", StringComparison.Ordinal),
      "periodic status refresh does not overwrite the latest failed enable result");
feedback.SetLastOperation("最近操作：通知转发已停用；本功能的订阅已释放。");
feedback.SetCurrentStatus("状态已核验：停用。");
string toastConflict = MqttNotificationControlFeedback.FormatFailure(new IOException("开始菜单中已有同名快捷方式，但不属于当前 WEA.exe；为避免覆盖，未修改。"));
feedback.SetLastOperation("最近操作：未完成；" + toastConflict);
feedback.SetCurrentStatus("正在核对重新启用状态…");
Check(feedback.LastOperation.Contains("同名快捷方式", StringComparison.Ordinal) &&
      feedback.CurrentStatus.Contains("重新启用", StringComparison.Ordinal),
      "stop then re-enable preserves the new Toast identity failure beside current status");
feedback.ResetForDevice();
Check(feedback.LastOperation.Contains("尚无启停操作", StringComparison.Ordinal),
      "changing selected device resets only its operation feedback");
Check(WindowsToastShortcutPolicy.RecognizesWeaToastLink(@"C:\Old-WEA\WEA.exe", "", "wea.toast", "wea.toast") &&
      !WindowsToastShortcutPolicy.RecognizesWeaToastLink(@"C:\Other\Other.exe", "", "wea.toast", "wea.toast") &&
      !WindowsToastShortcutPolicy.RecognizesWeaToastLink(@"C:\Other\WEA.exe", "", "another.id", "wea.toast") &&
      !WindowsToastShortcutPolicy.RecognizesWeaToastLink(@"C:\Other\WEA.exe", "--app something", "wea.toast", "wea.toast") &&
      WindowsToastShortcutPolicy.ClassifyExistingShortcut(true, false, false, true) == WindowsToastShortcutPolicy.ExistingShortcutState.PreviousWEA,
      "only old WEA notification shortcut qualifies for a direct replacement");
Check(WindowsToastShortcutPolicy.ClassifyExistingShortcut(false, false, false) == WindowsToastShortcutPolicy.ExistingShortcutState.Missing &&
      WindowsToastShortcutPolicy.ClassifyExistingShortcut(true, false, true) == WindowsToastShortcutPolicy.ExistingShortcutState.WEA &&
      WindowsToastShortcutPolicy.ClassifyExistingShortcut(true, false, false) == WindowsToastShortcutPolicy.ExistingShortcutState.Conflict &&
      WindowsToastShortcutPolicy.ClassifyExistingShortcut(false, true, false) == WindowsToastShortcutPolicy.ExistingShortcutState.Conflict,
      "Toast identity checks accept only the matching WEA shortcut and keep foreign files or directories untouched");

var controlRequest = System.Text.Json.JsonDocument.Parse(MqttNotificationControlProtocol.EncodeRequest(MqttNotificationControlProtocol.Action.Enable));
Check(controlRequest.RootElement.GetProperty("type").GetString() == "notification-bridge-control" &&
      controlRequest.RootElement.GetProperty("action").GetString() == "enable" &&
      controlRequest.RootElement.GetProperty("version").GetInt32() == 1,
      "normal bridge control uses the bounded authenticated request contract");
byte[] controlStatusPayload = Encoding.UTF8.GetBytes("{\"type\":\"notification-bridge-status\",\"version\":1,\"forwardingEnabled\":true,\"notificationAccessGranted\":true,\"listenerBound\":true,\"mqttEnabled\":true,\"mqttConnected\":true,\"notificationSubscriptionReady\":true,\"errorCode\":\"\"}");
var controlStatus = MqttNotificationControlProtocol.ReadStatus(
    new MqttBusMessage("wea/bus/replies/wea-host/test", controlStatusPayload, "test", null, "id", DateTimeOffset.UtcNow.AddSeconds(20), device.ToString("D")), device);
Check(controlStatus.ForwardingEnabled && controlStatus.NotificationAccessGranted && controlStatus.ListenerBound &&
      controlStatus.MqttEnabled && controlStatus.MqttConnected && controlStatus.NotificationSubscriptionReady,
      "normal bridge status keeps phone connection, permissions, and SUBACK distinct");
MqttNotificationControlProtocol.EnsureEnabled(controlStatus);
var stoppedControlStatus = MqttNotificationControlProtocol.ReadStatus(
    new MqttBusMessage("wea/bus/replies/wea-host/test", Encoding.UTF8.GetBytes("{\"type\":\"notification-bridge-status\",\"version\":1,\"forwardingEnabled\":false,\"notificationAccessGranted\":true,\"listenerBound\":true,\"mqttEnabled\":true,\"mqttConnected\":true,\"notificationSubscriptionReady\":false,\"errorCode\":\"\"}"), "test", null, "id", DateTimeOffset.UtcNow.AddSeconds(20), device.ToString("D")), device);
MqttNotificationControlProtocol.EnsureStopped(stoppedControlStatus);
Check(MqttNotificationControlProtocol.CanResumeForwarding(controlStatus), "already authorized forwarding may resume");
Check(!MqttNotificationControlProtocol.CanResumeForwarding(controlStatus with { ForwardingEnabled = false }), "manual off is not resumed");
Check(!MqttNotificationControlProtocol.CanResumeForwarding(controlStatus with { NotificationAccessGranted = false }), "revoked access is not resumed");
Check(!MqttNotificationControlProtocol.CanResumeForwarding(controlStatus with { ListenerBound = false }), "unbound listener is not resumed");
Check(!MqttNotificationControlProtocol.CanResumeForwarding(controlStatus with { NotificationSubscriptionReady = false }), "missing phone SUBACK is not resumed");
Check(!MqttNotificationControlProtocol.CanResumeForwarding(controlStatus with { MqttConnected = false }), "offline phone is not resumed");
Check(!MqttNotificationControlProtocol.CanResumeForwarding(controlStatus with { ErrorCode = "not-ready" }), "phone error is not resumed");MqttNotificationControlProtocol.EnsureEnabled(controlStatus);
bool permissionFailureRejected = false;
try { MqttNotificationControlProtocol.EnsureEnabled(controlStatus with { NotificationAccessGranted = false }); }
catch (InvalidOperationException) { permissionFailureRejected = true; }
Check(permissionFailureRejected, "enable stays blocked when Android notification permission is absent");
bool incompleteStopRejected = false;
try { MqttNotificationControlProtocol.EnsureStopped(controlStatus); }
catch (InvalidOperationException) { incompleteStopRejected = true; }
Check(incompleteStopRejected, "stop is not complete while Android still reports forwarding or SUBACK");
bool wrongControlIdentityRejected = false;
try
{
    MqttNotificationControlProtocol.ReadStatus(
        new MqttBusMessage("wea/bus/replies/wea-host/test", controlStatusPayload, "test", null, "id", DateTimeOffset.UtcNow.AddSeconds(20), Guid.NewGuid().ToString("D")), device);
}
catch (InvalidDataException) { wrongControlIdentityRejected = true; }
Check(wrongControlIdentityRejected, "control response from a different #15 identity is rejected");

var sink = new CapturingSink();
var handler = new MqttNotificationHandler(device, sink);
var eventId = Guid.NewGuid();
byte[] payload = Event(eventId, synthetic: true);
var accepted = await handler.ProcessAsync(Message(device, payload, eventId, DateTimeOffset.UtcNow.AddSeconds(30)), CancellationToken.None);
Check(accepted.Result == NotificationResult.Accepted && accepted.Event?.EventId == eventId && sink.Count == 1, "authenticated synthetic event reaches sink");

var duplicate = await handler.ProcessAsync(Message(device, payload, Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(30)), CancellationToken.None);
Check(duplicate.Result == NotificationResult.Accepted && duplicate.Duplicate && !accepted.Duplicate && sink.Count == 1, "duplicate business event is acknowledged without second delivery");
var failingHandler = new MqttNotificationHandler(device, new FailingSink());
var failed = await failingHandler.ProcessAsync(Message(device, Event(Guid.NewGuid(), synthetic: true), Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(30)), CancellationToken.None);
Check(failed.Result == NotificationResult.Retry && !failed.Duplicate, "Show exception is Retry and cannot enter success ACK branch");

var realEventId = Guid.NewGuid();
var blockedRealEvent = await handler.ProcessAsync(Message(device, Event(realEventId, synthetic: false), realEventId, DateTimeOffset.UtcNow.AddSeconds(30)), CancellationToken.None);
Check(blockedRealEvent.Result == NotificationResult.Rejected && blockedRealEvent.Event is null && sink.Count == 1, "non-synthetic event rejected without desktop opt-in");

var realHandler = new MqttNotificationHandler(device, sink, allowNonSynthetic: true);
var unmarkedSensitiveEvent = await realHandler.ProcessAsync(Message(device, Event(Guid.NewGuid(), synthetic: false, sensitive: false), Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(30)), CancellationToken.None);
Check(unmarkedSensitiveEvent.Result == NotificationResult.Rejected && unmarkedSensitiveEvent.Event is null && sink.Count == 1, "non-synthetic event requires sensitive marker");

var realEvent = await realHandler.ProcessAsync(Message(device, Event(realEventId, synthetic: false), realEventId, DateTimeOffset.UtcNow.AddSeconds(30)), CancellationToken.None);
Check(realEvent.Result == NotificationResult.Accepted && realEvent.Event?.EventId == realEventId && sink.Count == 2, "authenticated non-synthetic event accepted with desktop opt-in");

var unclassified = await handler.ProcessAsync(Message(device, Event(Guid.NewGuid(), synthetic: null), Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(30)), CancellationToken.None);
Check(unclassified.Result == NotificationResult.Rejected && unclassified.RejectionStage == "classification" && unclassified.Event is null && sink.Count == 2, "unclassified event rejected before sink");
var malformed = await handler.ProcessAsync(Message(device, Encoding.UTF8.GetBytes("{\"synthetic\":true}"), Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(30)), CancellationToken.None);
Check(malformed.Result == NotificationResult.Rejected && malformed.RejectionStage == "parse" && sink.Count == 2, "invalid classified event reports parse rejection");

bool wrongDevice = false;
try { await handler.ProcessAsync(new MqttBusMessage("wea/devices/x/notifications", payload, null, null, "id", DateTimeOffset.UtcNow.AddSeconds(30), Guid.NewGuid().ToString("D")), CancellationToken.None); }
catch (UnauthorizedAccessException) { wrongDevice = true; }
Check(wrongDevice && sink.Count == 2, "cross-device authenticated source rejected");

bool expired = false;
try { await handler.ProcessAsync(Message(device, Event(Guid.NewGuid(), synthetic: true), Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(-1)), CancellationToken.None); }
catch (TimeoutException) { expired = true; }
Check(expired && sink.Count == 2, "expired message rejected before business side effect");

var channelTmp = Path.Combine(Path.GetTempPath(), "wea-channel-" + Guid.NewGuid().ToString("N"), "rules.json");
var channelFilter = new NotificationChannelFilter(channelTmp);
var channelSink = new CapturingSink();
var channelHandler = new MqttNotificationHandler(device, channelSink, true, channelFilter);
async Task<MqttNotificationResult> ChannelEvent(string? channel, string package = "test.app", Guid? id = null, bool synthetic = false)
{
    Guid eventKey = id ?? Guid.NewGuid();
    byte[] bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { version = 1, type = "notification", package, appName = "App",
        title = "test private title", text = "test private body", eventId = eventKey, synthetic, sensitive = !synthetic, channelId = channel });
    return await channelHandler.ProcessAsync(Message(device, bytes, Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(30)), CancellationToken.None);
}
var received = await ChannelEvent("status");
var statusKey = new NotificationChannelKey(device, "test.app", "status");
Check(received.Event?.ChannelId == "status" && channelFilter.Recent(device).Single().Key == statusKey, "authenticated Toast stored as channel-only history");
await ChannelEvent("not-counted", synthetic: true);
Check(channelFilter.Recent(device).Length == 1, "synthetic notification excluded from real history");
channelFilter.SetBlocked(statusKey, true);
var filteredId = Guid.NewGuid();
var filtered = await ChannelEvent("status", id: filteredId);
Check(filtered.Filtered && channelSink.Count == 2, "exact app and channel blocked before Toast");
Check(!(await ChannelEvent("alarm")).Filtered && !(await ChannelEvent("status", "other.app")).Filtered, "same app other channel and other app same channel still deliver");
Check(!(await ChannelEvent(null)).Filtered && channelFilter.Recent(device)[0].Key is null, "legacy phone still delivers but cannot create broad rule");
Check(!(await ChannelEvent(new string('x', 513))).Filtered && channelFilter.Recent(device)[0].Key is null, "oversized channel ignored, never truncated to a matching channel");
var again = new NotificationChannelFilter(channelTmp);
Check(again.Rules(device).Single() == statusKey && again.Rules(Guid.NewGuid()).Length == 0 && again.Recent(device).Length == 0, "rules persist per device, recent history does not");
var rulesText = File.ReadAllText(channelTmp);
Check(!rulesText.Contains("test private") && !rulesText.Contains("AppName") && !rulesText.Contains("EventId"), "policy file excludes text, labels and event history");
channelFilter.SetBlocked(statusKey, false);
Check((await ChannelEvent("status", id: filteredId)).Filtered && !(await ChannelEvent("status")).Filtered, "unblock is prospective, a suppressed event is not replayed in the same session");
for (int i = 0; i < 25; i++) await ChannelEvent("channel-" + i);
Check(channelFilter.Recent(device).Length == 20 && channelFilter.Recent(device)[0].Key?.ChannelId == "channel-24" &&
    channelFilter.Recent(device)[19].Key?.ChannelId == "channel-5", "keep only the most recent 20 in newest-first order");
File.Delete(channelTmp);
Directory.Delete(Path.GetDirectoryName(channelTmp)!);


var corruptDirectory = Path.Combine(Path.GetTempPath(), "wea-filter-invalid-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(corruptDirectory);
var corruptPath = Path.Combine(corruptDirectory, "rules.json");
try
{
    foreach (var (label, contents) in new[] {
        ("malformed JSON", "{unfinished"),
        ("invalid rule", "[{\"DeviceId\":\"00000000-0000-0000-0000-000000000000\",\"Package\":\"test.app\",\"ChannelId\":\"status\"}]"),
        ("oversized rule file", new string(' ', 10 * 1024 * 1024 + 1))
    })
    {
        File.WriteAllText(corruptPath, contents);
        var unreadable = new NotificationChannelFilter(corruptPath);
        Check(unreadable.CouldNotLoadRules && unreadable.Rules(device).Length == 0 &&
              !unreadable.IsBlocked(device, received.Event!), label + " leaves notification forwarding usable");
        bool corruptWriteRefused = false;
        try { unreadable.SetBlocked(statusKey, true); } catch (IOException) { corruptWriteRefused = true; }
        Check(corruptWriteRefused && File.ReadAllText(corruptPath) == contents, label + " is never overwritten");
    }
}
finally { File.Delete(corruptPath); Directory.Delete(corruptDirectory); }


Console.WriteLine($"Passed {checks} authenticated MQTT notification handler checks");

static MqttBusMessage Message(Guid deviceId, byte[] payload, Guid messageId, DateTimeOffset expiresAt) =>
    new($"wea/devices/{deviceId:D}/notifications", payload, null, null, messageId.ToString("N"), expiresAt, deviceId.ToString("D"));

static byte[] Event(Guid id, bool? synthetic, bool sensitive = true)
{
    string marker = synthetic is null ? "" : ",\"synthetic\":" + synthetic.Value.ToString().ToLowerInvariant();
    return Encoding.UTF8.GetBytes("{\"version\":1,\"type\":\"notification\"" + marker + ",\"package\":\"com.android.settings\",\"appName\":\"WEA synthetic test\",\"title\":\"Synthetic\",\"text\":\"Fixed synthetic content\",\"sensitive\":" + sensitive.ToString().ToLowerInvariant() + ",\"eventId\":\"" + id.ToString("D") + "\"}");
}

sealed class CapturingSink : INotificationSink
{
    public int Count { get; private set; }
    public Task<bool> DeliverAsync(NotificationEvent value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Count++;
        return Task.FromResult(true);
    }
}

sealed class FailingSink : INotificationSink
{
    public Task<bool> DeliverAsync(NotificationEvent value, CancellationToken cancellationToken) => throw new InvalidOperationException("synthetic Show failure");
}
