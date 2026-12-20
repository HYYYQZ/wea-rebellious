using Wea.Core;
var scope = new ReverseScope(Guid.NewGuid(), Guid.NewGuid());
var c = new ReverseContext(scope,true,true,true);
var now = DateTimeOffset.UtcNow;
int checks=0, writes=0;
void Check(bool value,string name) { if (!value) throw new Exception(name); checks++; Console.WriteLine("PASS "+name); }
ReverseText Clip(ulong seq) => new(scope,Guid.NewGuid(),seq,now.AddSeconds(10),"same synthetic text");
var gate = new ReverseTextReceipt(scope);
bool Apply(ReverseText clip) => gate.TryApply(clip,now,()=>c,m=>{writes++;return true;});
Check(ReverseClipboardPolicy.MayRead(c with { OptedIn=false }, ReverseOrigin.VerifiedUserCopy, false)==ReverseDecision.Denied,"default off");
Check(ReverseClipboardPolicy.MayRead(c with { ForegroundCanRead=false }, ReverseOrigin.VerifiedUserCopy, true)==ReverseDecision.Denied,"no background fallback");
Check(ReverseClipboardPolicy.MayRead(c, ReverseOrigin.Unknown, false)==ReverseDecision.ExplicitOnly,"unknown provenance cannot trigger automatic read");
Check(ReverseClipboardPolicy.MayRead(c, ReverseOrigin.Unknown, true)==ReverseDecision.Accepted,"explicit one-shot foreground fallback");
Check(ReverseClipboardPolicy.MayRead(c, ReverseOrigin.RemoteWrite, true)==ReverseDecision.SuppressEcho,"remote marker prevents echo");
Check(ReverseClipboardPolicy.MayRead(c, ReverseOrigin.LocalInput, false)==ReverseDecision.SuppressEcho,"IME write never emits");
Check(ReverseClipboardPolicy.MayRead(c, ReverseOrigin.VerifiedUserCopy, false)==ReverseDecision.Accepted,"platform-proven user copying only");
var first=Clip(1);
Check(Apply(first) && writes==1,"authenticated target receives tagged write");
Check(!Apply(first with { Sequence=2 }) && writes==1,"same message ID cannot be replayed");
Check(Apply(Clip(2)) && writes==2,"new copy of identical text allowed");
Check(!Apply(Clip(1)),"late copy cannot overwrite new copy");
Check(!Apply(Clip(3) with { Scope=scope with { Device=Guid.NewGuid() } }),"other device denied");
Check(!Apply(Clip(3) with { Scope=scope with { Epoch=Guid.NewGuid() } }),"other epoch denied");
Check(!Apply(Clip(3) with { ExpiresAt=now }),"expired denied");
Check(!Apply(Clip(3) with { ExpiresAt=now.AddSeconds(16) }),"future validity bounded");
Check(!Apply(Clip(3) with { Text=new string('中',22000) }),"UTF-8 byte bound");
Check(!Apply(Clip(3) with { Text="\ud800" }),"invalid UTF-16 rejected");
var failed=Clip(3);
Check(!gate.TryApply(failed,now,()=>c,_=>false) && !Apply(failed),"failed write is not retried");
int reads=0;
Check(!gate.TryApply(Clip(4),now,()=>++reads==1?c:c with { OptedIn=false },_=>throw new Exception("wrongly wrote")),"revocation during validation blocks write");
gate.Retire();
Check(!Apply(Clip(5)) && writes==2,"disconnect retires old session permanently");

var activation = new ScrcpyReverseActivation(new ReverseScope(scope.Device, Guid.NewGuid()), Guid.NewGuid());
var live = new ScrcpyReverseState(activation, true, true);
var ingress = new ScrcpyReverseIngress(activation);
int taggedWrites=0;
ScrcpyReverseObservation Observed(ulong seq) => new(activation,
    Clip(seq) with { Scope=activation.Scope }, ReverseOrigin.VerifiedUserCopy, false, true);
bool Store(ReverseText _) { taggedWrites++; return true; }
bool Receive(ScrcpyReverseObservation value) => ingress.TryApply(value,now,()=>live,Store);
Check(!Receive(Observed(1) with { ChangedAfterEnable=false }),"scrcpy must not replay clipboard present on enable");
Check(!Receive(Observed(1) with { Sensitive=true }),"scrcpy rejects sensitive data before Windows writer");
foreach(var origin in new[]{ReverseOrigin.RemoteWrite,ReverseOrigin.LocalInput,ReverseOrigin.Unknown})
    Check(!Receive(Observed(1) with { Origin=origin }),"scrcpy rejects " + origin);
Check(!Receive(Observed(1) with { Activation=activation with { ControlSession=Guid.NewGuid() } }),
    "different control window cannot supply a valid frame using same paired device");
live = live with { UserEnabled=false };
Check(!Receive(Observed(1)) && taggedWrites==0,"disabled scrcpy receiver makes no clipboard write");
live = live with { UserEnabled=true, OwnsPairedControlSession=false };
Check(!Receive(Observed(1)) && taggedWrites==0,"scrcpy marks alone never prove paired session");
live = new(activation,true,true);
Check(Receive(Observed(1)) && Receive(Observed(2)) && taggedWrites==2,
    "fresh copy of equivalent text can reach the one tagged writer");
int rechecks=0;
Check(!ingress.TryApply(Observed(3),now,()=> ++rechecks==1 ? live : live with {
    Activation=activation with { ControlSession=Guid.NewGuid() } }, Store) && taggedWrites==2,
    "session replacement before write suppresses frame");
ingress.Retire();
Check(!Receive(Observed(4)) && taggedWrites==2,"closed scrcpy session stays retired");

var watched=Observed(5) with { Origin=ReverseOrigin.ObservedNewClipboardChange };
var freshIngress=new ScrcpyReverseIngress(activation);
Check(freshIngress.TryApply(watched,now,()=>live,Store),"opted-in control session accepts observed new text without claiming manual copy");
Check(!freshIngress.TryApply(watched with { Sensitive=true, Clip=watched.Clip with { Sequence=6, MessageId=Guid.NewGuid() } },
    now,()=>live,Store),"observed new text still obeys the sensitivity filter");
Check(ReverseClipboardPolicy.MayRead(c,ReverseOrigin.ObservedNewClipboardChange,false)==ReverseDecision.ExplicitOnly,
    "ordinary companion does not acquire the control session opt-in");
Console.WriteLine($"Passed {checks} reverse clipboard policy checks");
