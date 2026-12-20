using System;
using System.Threading;

namespace Wea.Core {
 public enum AdbServerState { Ready, Refused, Unknown }
 public interface IAdbServerRuntime {
  AdbServerState Probe();
  void StartDirectServer();
  void Delay(int milliseconds);
 }
 // Only a proven connection refusal can trigger a start. Other failures are not
 // classified as absence, and this type never sends a kill command.
 public sealed class AdbServerCoordinator {
  readonly IAdbServerRuntime runtime;
  public AdbServerCoordinator(IAdbServerRuntime value){if(value==null)throw new ArgumentNullException("value");runtime=value;}
  public void EnsureReady(){
   var initial=runtime.Probe();if(initial==AdbServerState.Ready)return;
   if(initial!=AdbServerState.Refused)throw new InvalidOperationException("无法确认本机 ADB 服务状态，未启动或替换任何服务；请检查 5037 端口占用或服务响应。");
   runtime.StartDirectServer();
   for(int i=0;i<20;i++){runtime.Delay(250);var next=runtime.Probe();if(next==AdbServerState.Ready)return;if(next==AdbServerState.Unknown)throw new InvalidOperationException("ADB 服务启动期间端口状态变得不明确，已停止等待且未替换其他服务。");}
   throw new TimeoutException("自带 ADB 服务未能在规定时间内就绪，请检查依赖和端口状态。");
  }
 }
}
