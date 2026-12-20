using System;

namespace Wea.Core {
 // An experimental local gate, not an authenticator or a network protocol.
 // The caller must authenticate the peer and bind the phone's explicit approval
 // to the same live channel. A new channel (even to the same phone) needs new approval.
 internal sealed class PairingDeliveryGate {
  enum Phase { AwaitingPhone, Approved, Closed }
  readonly object sync=new object();
  readonly object channel;
  readonly string transportId;
  readonly TimeProvider clock;
  readonly long started;
  readonly TimeSpan timeout;
  Phase phase;

  internal PairingDeliveryGate(object verifiedChannel,string currentTransportId,TimeProvider clock,TimeSpan timeout){
   channel=verifiedChannel??throw new ArgumentNullException(nameof(verifiedChannel));
   if(string.IsNullOrWhiteSpace(currentTransportId))throw new ArgumentException("Confirmed transport required",nameof(currentTransportId));
   if(timeout<=TimeSpan.Zero||timeout>TimeSpan.FromMinutes(2))throw new ArgumentOutOfRangeException(nameof(timeout));
   this.clock=clock??throw new ArgumentNullException(nameof(clock));
   transportId=currentTransportId;
   this.timeout=timeout;
   started=clock.GetTimestamp();
  }

  // On a disconnect or any user selection change call Cancel immediately,
  // even if the original transport subsequently becomes available again.
  internal void Cancel(){lock(sync){phase=Phase.Closed;}}

  internal bool ApproveFromPhone(object verifiedChannel,bool approved){
   lock(sync){
    if(!IsOpen()||phase!=Phase.AwaitingPhone||!ReferenceEquals(channel,verifiedChannel))return false;
    phase=approved?Phase.Approved:Phase.Closed;
    return approved;
   }
  }

  // The handoff must use the very same authenticated channel, never reopen it.
  // A failed send requires a fresh confirmation rather than reusing this grant.
  internal bool TryConsume(object verifiedChannel,string currentTransportId){
   lock(sync){
    if(!IsOpen())return false;
    if(!ReferenceEquals(channel,verifiedChannel)||!string.Equals(transportId,currentTransportId,StringComparison.Ordinal)){
     phase=Phase.Closed;
     return false;
    }
    if(phase!=Phase.Approved)return false;
    phase=Phase.Closed;
    return true;
   }
  }

  bool IsOpen(){
   if(phase!=Phase.Closed&&clock.GetElapsedTime(started)>=timeout)phase=Phase.Closed;
   return phase!=Phase.Closed;
  }
 }
}
