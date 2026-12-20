using System;
namespace Wea.Core {
 public enum HeartbeatAction { None, SendPing, Reconnect }
 public enum HeartbeatState { Disconnected, ConnectedUnverified, Healthy, AwaitingPong, TimedOut }
 // Pure application-level heartbeat state. Caller must authenticate the peer
 // and supply monotonic milliseconds; tokens correlate messages, not identity.
 public sealed class BridgeHeartbeat {
  readonly long intervalMs,timeoutMs;long lastObserved,lastSent;Guid pending;
  public HeartbeatState State {get;private set;}
  public BridgeHeartbeat(long interval,long timeout){if(interval<=0||timeout<=interval)throw new ArgumentOutOfRangeException("timeout");intervalMs=interval;timeoutMs=timeout;State=HeartbeatState.Disconnected;}
  public void Connected(long now){if(now<0)throw new ArgumentOutOfRangeException("now");lastObserved=lastSent=now;pending=Guid.Empty;State=HeartbeatState.ConnectedUnverified;}
  public void Disconnected(){pending=Guid.Empty;State=HeartbeatState.Disconnected;}
  void Observe(long now){if(now<0||now<lastObserved)throw new ArgumentOutOfRangeException("now","Monotonic time cannot move backwards");lastObserved=now;}
  public HeartbeatAction Tick(long now,out Guid pingId){
   pingId=Guid.Empty;if(State==HeartbeatState.Disconnected)return HeartbeatAction.None;Observe(now);
   if(State==HeartbeatState.TimedOut)return HeartbeatAction.Reconnect;
   if(State==HeartbeatState.AwaitingPong){if(now-lastSent>=timeoutMs){pending=Guid.Empty;State=HeartbeatState.TimedOut;return HeartbeatAction.Reconnect;}return HeartbeatAction.None;}
   if(now-lastSent<intervalMs)return HeartbeatAction.None;
   pending=Guid.NewGuid();lastSent=now;State=HeartbeatState.AwaitingPong;pingId=pending;return HeartbeatAction.SendPing;
  }
  public bool Pong(Guid pingId,long now){
   if(State==HeartbeatState.Disconnected)return false;Observe(now);
   if(State!=HeartbeatState.AwaitingPong)return false;
   if(now-lastSent>=timeoutMs){pending=Guid.Empty;State=HeartbeatState.TimedOut;return false;}
   if(pingId==Guid.Empty || pingId!=pending)return false;
   pending=Guid.Empty;State=HeartbeatState.Healthy;return true;
  }
 }
}
