using System;
using System.Threading;
using System.Threading.Tasks;
using Wea.Core;

static class PairingDeliveryGateFixture {
 sealed class ManualTime:TimeProvider {
  internal long Now;
  public override long TimestampFrequency=>1000;
  public override long GetTimestamp()=>Now;
 }

 internal static void Run(Action<bool,string> check){
  var channelA=new object();
  var channelB=new object();
  var clock=new ManualTime();
  PairingDeliveryGate Begin()=>new PairingDeliveryGate(channelA,"11",clock,TimeSpan.FromSeconds(20));

  var gate=Begin();
  check(!gate.TryConsume(channelA,"11"),"no delivery without phone approval");
  check(!gate.ApproveFromPhone(channelB,true),"a different channel cannot approve");
  check(!gate.TryConsume(channelA,"11"),"wrong channel approval has no effect");
  check(gate.ApproveFromPhone(channelA,true),"bound phone approves");
  check(!gate.ApproveFromPhone(channelA,true),"repeated approval rejected");

  int deliveries=0;
  Parallel.For(0,32,_=>{if(gate.TryConsume(channelA,"11"))Interlocked.Increment(ref deliveries);});
  check(deliveries==1,"parallel consumers obtain one grant only");
  check(!gate.TryConsume(channelA,"11"),"spent grant is not reusable");

  gate=Begin();
  check(!gate.ApproveFromPhone(channelA,false),"decline never approves");
  check(!gate.ApproveFromPhone(channelA,true)&&!gate.TryConsume(channelA,"11"),"decline is terminal");

  gate=Begin();
  gate.Cancel();
  check(!gate.ApproveFromPhone(channelA,true),"switch before phone approval cancels the old attempt");
  check(!gate.TryConsume(channelA,"11"),"return to the first selection does not revive it");

  gate=Begin();
  check(gate.ApproveFromPhone(channelA,true)&&!gate.TryConsume(channelA,"22"),"selection changed after approval cancels delivery");
  check(!gate.TryConsume(channelA,"11"),"old selection cannot consume after mismatch");

  gate=Begin();
  check(gate.ApproveFromPhone(channelA,true)&&!gate.TryConsume(channelB,"11"),"new channel with same transport ID cannot reuse approval");
  check(!gate.TryConsume(channelA,"11"),"replacement channel aborts original attempt");

  gate=Begin();
  clock.Now+=20000;
  check(!gate.ApproveFromPhone(channelA,true),"approval at expiry is rejected");
  gate=Begin();
  check(gate.ApproveFromPhone(channelA,true),"approval within deadline");
  clock.Now+=20001;
  check(!gate.TryConsume(channelA,"11"),"expired approval cannot permit delivery");
 }
}
