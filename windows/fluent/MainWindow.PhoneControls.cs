using System;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Wea.MqttBus;

namespace Wea.App;
public partial class MainWindow
{
    // Device-origin requests are routed only by the authenticated broker's exact
    // topic and revalidated against the currently selected device/connection.
    async Task HandlePhoneControlAsync(MqttBusinessBusConnection connection, Guid identity, MqttBusMessage message, CancellationToken ct)
    {
        if (message.SourceDeviceId != identity.ToString("D") || message.Topic != $"wea/devices/{identity:D}/desktop-control" ||
            message.CorrelationId is not { Length: 32 } id || !Guid.TryParseExact(id, "N", out _) ||
            message.ResponseTopic != $"wea/bus/replies/{identity:D}/{id}" ||
            message.ExpiresAtUtc is null || message.IsExpired() || message.Payload.Length > 32) return;
        var action = Encoding.UTF8.GetString(message.Payload);
        if (action is not ("status" or "audio-on" or "audio-off" or "close-windows" or "close-displays")) return;
        var generation = connection.Status.ConnectionEpoch;
        if (Dispatcher.HasShutdownStarted) return;
        try {
            var operation = await Dispatcher.InvokeAsync(async () => {
                var target = GetAuthenticatedDeviceTarget(null);
                bool Current() => !ct.IsCancellationRequested && !message.IsExpired() && !exiting && !mqttShutdownPending &&
                    !readOnlyDeviceRefresh && target != null && target.DeviceId == identity &&
                    ReferenceEquals(target.Connection, connection) && connection.Status.ConnectionEpoch == generation &&
                    SameScreenDevice(target, GetAuthenticatedDeviceTarget(null));
                if (!Current()) return;
                bool ok = true;
                if (action is "audio-on" or "audio-off") {
                    try {
                        pinStore.SetMirrorAudio(identity, action == "audio-on");
                        audioAttempted=null;
                        deviceCard?.RefreshDeviceAudio();
                        KickDeviceAudio();
                        // Wait for the real stop before claiming the action succeeded.
                        if (action == "audio-off") {
                            var until=Environment.TickCount64+3500;
                            while (Current() && Environment.TickCount64<until && (deviceAudioBusy ||
                                SameScreenDevice(target,deviceAudioOwner) && deviceAudioProcess.HasProcess))
                                await Task.Delay(100);
                            ok = !DeviceAudioEnabled(target) && !deviceAudioBusy &&
                                !(SameScreenDevice(target,deviceAudioOwner) && deviceAudioProcess.HasProcess);
                        }
                    } catch (Exception) { ok=false; }
                } else if(action is "close-windows" or "close-displays") {
                    try {
                        bool Authorize() => !Dispatcher.HasShutdownStarted && Dispatcher.Invoke(Current);
                        var remaining=await Task.Run(() => action=="close-displays" ?
                            Wea.Fluent.ApplicationLaunch.CloseDisplayWindowsAsync(identity,target.Transport,target.Epoch,Authorize) :
                            Wea.Fluent.ApplicationLaunch.CloseVirtualWindowsAsync(identity,target.Transport,target.Epoch,Authorize));
                        ok=remaining==0;
                        KickDeviceAudio();
                    } catch(Exception) { ok=false; }
                }
                if (!Current()) return;
                var counts=Wea.Fluent.ApplicationLaunch.DisplayWindowCounts(identity,target.Transport,target.Epoch);
                var payload=JsonSerializer.SerializeToUtf8Bytes(new {
                    ok, enabled=DeviceAudioEnabled(target),
                    running=SameScreenDevice(target,deviceAudioOwner) && deviceAudioProcess.HasProcess,
                    switching=deviceAudioBusy,
                    windows=counts.Virtual,
                    displays=counts.Total
                });
                await connection.ReplyAsync(message,payload,ct);
            });
            await operation;
        } catch (Exception) { /* No acknowledgement on expired or invalidated session. */ }
    }
}
