using System.Text;
using System.Text.Json;
using Wea.Notification;

static class Tests
{
    private static int checks;
    private static void Check(bool value, string reason){checks++;if(!value)throw new Exception(reason);}
    private static byte[] Event(Guid id, string package="org.example.synthetic",string? appName="示例应用", string title="测试",string text="仅合成数据",bool sensitive=true)
    {
        var obj = new Dictionary<string,object?>{["version"]=1,["type"]="notification",["package"]=package,["title"]=title,["text"]=text,["sensitive"]=sensitive,["eventId"]=id.ToString("D")};
        if(appName!=null)obj["appName"]=appName;
        return JsonSerializer.SerializeToUtf8Bytes(obj);
    }
    private sealed class FragmentedStream : MemoryStream
    {
        public FragmentedStream(byte[] data):base(data){}
        public override ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken token = default) => base.ReadAsync(destination[..Math.Min(1,destination.Length)], token);
    }
    private sealed class BlockingSink : INotificationSink
    {
        public int Count;public TaskCompletionSource<bool> Completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> DeliverAsync(NotificationEvent e,CancellationToken ct){Count++;return Completion.Task;} // ignores cancellation deliberately
    }
    private sealed class SyncBlockingSink : INotificationSink
    {
        public int Count; public readonly TaskCompletionSource<bool> Entered=new(TaskCreationOptions.RunContinuationsAsynchronously); public readonly TaskCompletionSource<bool> Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> DeliverAsync(NotificationEvent e,CancellationToken ct){Interlocked.Increment(ref Count);Entered.TrySetResult(true);Release.Task.GetAwaiter().GetResult();return Task.FromResult(true);}
    }
    private sealed class FirstSuccessThenBlock : INotificationSink
    {
        public int Count;public TaskCompletionSource<bool> Pending=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> DeliverAsync(NotificationEvent e,CancellationToken ct){Count++;return Count==1?Task.FromResult(true):Pending.Task;}
    }
    private sealed class BlockingCancelSink : INotificationSink
    {
        public int Count;public readonly TaskCompletionSource<bool> Release=new(TaskCreationOptions.RunContinuationsAsynchronously);public readonly TaskCompletionSource<bool> CallbackDone=new(TaskCreationOptions.RunContinuationsAsynchronously);public readonly TaskCompletionSource<bool> Delivery=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> DeliverAsync(NotificationEvent e,CancellationToken ct){Count++;ct.Register(()=>{Release.Task.GetAwaiter().GetResult();CallbackDone.TrySetResult(true);});return Delivery.Task;}
    }
    private sealed class SynchronousThrowSink : INotificationSink
    {
        public int Count;public readonly TaskCompletionSource<bool> Release=new(TaskCreationOptions.RunContinuationsAsynchronously);public readonly TaskCompletionSource<bool> CallbackDone=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> DeliverAsync(NotificationEvent e,CancellationToken ct){Count++;ct.Register(()=>{Release.Task.GetAwaiter().GetResult();CallbackDone.TrySetResult(true);});throw new InvalidOperationException("synthetic sync failure");}
    }
    private sealed class Sink : INotificationSink
    {
        public int Count; public bool Success=true;public bool Throws;public NotificationEvent? Last;
        public async Task<bool> DeliverAsync(NotificationEvent e,CancellationToken ct){Count++;Last=e;await Task.Delay(5,ct);if(Throws)throw new Exception("synthetic sink failure");return Success;}
    }
    private static async Task Main(string[] args)
    {
        if(args.Length==1 && args[0]=="--toast-synthetic") { Console.Write(ToastMarkup.Create(new NotificationEvent(Guid.NewGuid(),"org.example.synthetic","Synthetic <app>","Test & title","Text </text><actions> \u0000",true))); return; }
        var health=new BridgeFacts(false,false,false,false,false,false,false);Check(BridgeHealthEvaluator.Evaluate(health)==BridgeHealth.Disabled,"disabled intent");
        health=health with {RequestedEnabled=true};Check(BridgeHealthEvaluator.Evaluate(health)==BridgeHealth.NotInstalled,"not installed");
        health=health with {ServiceInstalled=true};Check(BridgeHealthEvaluator.Evaluate(health)==BridgeHealth.ServiceStopped,"not running");
        health=health with {ServiceRunning=true,Faulted=true};Check(BridgeHealthEvaluator.Evaluate(health)==BridgeHealth.Faulted,"host failure");
        health=health with {Faulted=false};Check(BridgeHealthEvaluator.Evaluate(health)==BridgeHealth.WaitingForDevice,"no device");
        health=health with {DeviceAvailable=true};Check(BridgeHealthEvaluator.Evaluate(health)==BridgeHealth.Authenticating,"device is not authenticated");
        health=health with {PeerAuthenticated=true};Check(BridgeHealthEvaluator.Evaluate(health)==BridgeHealth.WaitingForDesktop,"desktop sink missing");
        health=health with {DesktopSinkReady=true};Check(BridgeHealthEvaluator.Evaluate(health)==BridgeHealth.Ready,"all prerequisites");
        Check(BridgeHealthEvaluator.Evaluate(health with {ServiceRunning=false})==BridgeHealth.ServiceStopped,"stale ready facts cannot hide stopped service");
        var id=Guid.NewGuid();var data=Event(id);Check(NotificationParser.TryParse(data,out var n) && n!.EventId==id && n.AppName=="示例应用" && n.Sensitive,"valid v1");
        Check(NotificationParser.TryParse(Event(id,appName:null),out n) && n!.AppName=="未知应用","legacy appName");
        Check(!NotificationParser.TryParse(Event(id,appName:"  "),out _),"blank appName");
        Check(!NotificationParser.TryParse(Event(id,package:".bad"),out _) && !NotificationParser.TryParse(Event(id,package:"a..b"),out _) && !NotificationParser.TryParse(Event(id,package:"a/b"),out _),"package restrictions");
        Check(!NotificationParser.TryParse(Event(id,title:new string('x',513)),out _) && !NotificationParser.TryParse(Event(id,text:new string('x',4097)),out _),"field limits");
        Check(!NotificationParser.TryParse(Event(Guid.Empty),out _),"empty event id");
        Check(!NotificationParser.TryParse(new byte[]{0xc3,0x28},out _) && !NotificationParser.TryParse(new byte[NotificationParser.MaximumLineBytes+1],out _),"invalid utf8 and byte limit");
        var raw=Encoding.UTF8.GetString(data);var duplicate=Encoding.UTF8.GetBytes(raw.Insert(1,"\"version\":1,"));Check(!NotificationParser.TryParse(duplicate,out _),"duplicate keys");
        Check(!NotificationParser.TryParse(Encoding.UTF8.GetBytes(raw.Replace("\"sensitive\":true","\"sensitive\":\"true\"")),out _),"boolean required");
        Check(!NotificationParser.TryParse(Encoding.UTF8.GetBytes(raw.Replace("\"version\":1","\"version\":2")),out _),"version check");
        var malformedUnicode=Encoding.UTF8.GetBytes(raw.Replace("\"title\":","\"title\":\"\\ud800\",\"ignore\":"));Check(!NotificationParser.TryParse(malformedUnicode,out _),"unpaired unicode escape rejected");
        Check(!NotificationParser.TryParse(Encoding.UTF8.GetBytes("[]"),out _),"non-object rejected");
        Check(n==null || !n.ToString().Contains("仅合成数据"),"event ToString redacted");
        var stream=new MemoryStream(Encoding.UTF8.GetBytes("one\r\ntwo\n"));var lines=new BoundedNotificationLineReader(stream);
        Check(Encoding.UTF8.GetString((await lines.ReadAsync())!)=="one" && Encoding.UTF8.GetString((await lines.ReadAsync())!)=="two" && await lines.ReadAsync()==null,"framed lines and clean eof");
        var split=new BoundedNotificationLineReader(new FragmentedStream(Encoding.UTF8.GetBytes("甲\r\n乙\n")));Check(Encoding.UTF8.GetString((await split.ReadAsync())!)=="甲" && Encoding.UTF8.GetString((await split.ReadAsync())!)=="乙" && await split.ReadAsync()==null,"fragmented multibyte lines");
        var exact=new BoundedNotificationLineReader(new MemoryStream(Encoding.ASCII.GetBytes(new string('x',NotificationParser.MaximumLineBytes)+"\r\n")));Check((await exact.ReadAsync())!.Length==NotificationParser.MaximumLineBytes,"maximum CRLF length");
        bool truncated=false;try{await new BoundedNotificationLineReader(new MemoryStream(Encoding.UTF8.GetBytes("unfinished"))).ReadAsync();}catch(EndOfStreamException){truncated=true;}Check(truncated,"partial eof");
        bool oversized=false;try{await new BoundedNotificationLineReader(new MemoryStream(new byte[NotificationParser.MaximumLineBytes+2])).ReadAsync();}catch(InvalidDataException){oversized=true;}Check(oversized,"reader bounds before parsing");
        var markupEvent=new NotificationEvent(Guid.NewGuid(),"org.example.synthetic","示例 <app>","伪造 </text><actions>","内容 & \"引号\"\r\n表情 😀\u0000",true);
        var markup=ToastMarkup.Create(markupEvent);var xml=System.Xml.Linq.XDocument.Parse(markup);var binding=xml.Root!.Element("visual")!.Element("binding")!;var textNodes=binding.Elements("text").ToArray();
        Check(xml.Root.Name.LocalName=="toast" && xml.Root.Attributes().Count()==0 && binding.Attribute("template")!.Value=="ToastGeneric" && textNodes.Length==2 && !binding.Elements("actions").Any(),"toast markup structure");
        Check(textNodes[0].Value==markupEvent.Title && textNodes[1].Value=="内容 & \"引号\"\r\n表情 😀\uFFFD","toast data escaped and invalid controls replaced");
        Check(textNodes.Select(x => (string?)x.Attribute("hint-maxLines")).SequenceEqual(new[]{"1","2"}) &&
              !textNodes.Any(x => x.Value==markupEvent.AppName), "native title first; no duplicate app label; bounded body");
        var bodyOnly = System.Xml.Linq.XDocument.Parse(ToastMarkup.Create(new NotificationEvent(Guid.NewGuid(),"pkg","","","message",true)));
        Check(bodyOnly.Descendants("text").Select(x=>x.Value).SequenceEqual(new[]{"手机通知","message"}),"missing title gets generic native title, without app label");
        Check(!markup.Contains("<actions>") && !markup.Contains("activationType"),"notification content must not inject actions");
        var logo = new Uri("file:///C:/local-test/WEA%20logo.png");
        var withLogo=System.Xml.Linq.XDocument.Parse(ToastMarkup.Create(markupEvent,logo));
        var logoImage=withLogo.Descendants("image").Single();
        Check(logoImage.Attribute("placement")?.Value=="appLogoOverride" && logoImage.Attribute("src")?.Value==logo.AbsoluteUri && withLogo.Descendants("text").Count()==2,"toast includes optional local app logo and preserves text");
        foreach(var remote in new[]{new Uri("https://example.invalid/icon.png"),new Uri("file://server/path/icon.png"),new Uri("relative.png",UriKind.Relative)})
            Check(!System.Xml.Linq.XDocument.Parse(ToastMarkup.Create(markupEvent,remote)).Descendants("image").Any(),"nonlocal icon stays text-only");
        var odd=new NotificationEvent(Guid.NewGuid(),"org.example.synthetic","x","y","a\uD800b\uDC00c",true);var safeXml=System.Xml.Linq.XDocument.Parse(ToastMarkup.Create(odd));Check(safeXml.Descendants("text").Last().Value=="a\uFFFDb\uFFFDc","unpaired surrogates replaced");
        bool tooLarge=false;try{ToastMarkup.Create(new NotificationEvent(Guid.NewGuid(),"x","x",new string('x',513),"",true));}catch(ArgumentException){tooLarge=true;}Check(tooLarge,"toast field limit");
        var sink=new Sink();var processor=new NotificationProcessor(sink,2);var device=Guid.NewGuid();
        Check(await processor.ProcessAsync(Guid.Empty,data)==NotificationResult.Rejected && sink.Count==0,"authentication identity required");
        Check(await processor.ProcessAsync(device,data)==NotificationResult.Accepted && sink.Count==1,"delivery");
        Check(await processor.ProcessAsync(device,data)==NotificationResult.Accepted && sink.Count==1,"duplicate suppression");
        Check(await processor.ProcessAsync(Guid.NewGuid(),data)==NotificationResult.Accepted && sink.Count==2,"device scoped ids");
        var x=Event(Guid.NewGuid());sink.Success=false;Check(await processor.ProcessAsync(device,x)==NotificationResult.Retry,"failed sink retry");sink.Success=true;Check(await processor.ProcessAsync(device,x)==NotificationResult.Accepted,"retry accepted");
        Check(await processor.ProcessAsync(device,data)==NotificationResult.Accepted && sink.Count==5,"bounded eviction");
        var concurrent=Event(Guid.NewGuid());int before=sink.Count;var results=await Task.WhenAll(Enumerable.Range(0,20).Select(_=>processor.ProcessAsync(device,concurrent)));Check(results.All(r=>r==NotificationResult.Accepted) && sink.Count==before+1,"concurrent dedup");
        sink.Throws=true;Check(await processor.ProcessAsync(device,Event(Guid.NewGuid()))==NotificationResult.Retry,"sink exception retry");
        using var cts=new CancellationTokenSource();cts.Cancel();bool cancelled=false;try{await processor.ProcessAsync(device,Event(Guid.NewGuid()),cts.Token);}catch(OperationCanceledException){cancelled=true;}Check(cancelled,"cancellation propagated");
        var mixedSink=new FirstSuccessThenBlock();var mixed=new NotificationProcessor(mixedSink,deliveryTimeout:TimeSpan.FromMilliseconds(40));var doneEvent=Event(Guid.NewGuid());
        Check(await mixed.ProcessAsync(device,doneEvent)==NotificationResult.Accepted,"mixed setup");Check(await mixed.ProcessAsync(device,Event(Guid.NewGuid()))==NotificationResult.Retry,"mixed timeout");
        Check(await mixed.ProcessAsync(device,doneEvent)==NotificationResult.Accepted && mixedSink.Count==2,"previously accepted duplicates survive a stuck delivery");mixedSink.Pending.SetResult(false);
        var slow=new BlockingSink();var timed=new NotificationProcessor(slow,deliveryTimeout:TimeSpan.FromMilliseconds(40));var slowId=Guid.NewGuid();var slowEvent=Event(slowId);
        var started=System.Diagnostics.Stopwatch.StartNew();Check(await timed.ProcessAsync(device,slowEvent)==NotificationResult.Retry && started.Elapsed<TimeSpan.FromSeconds(3),"timeout returns promptly");
        Check(await timed.ProcessAsync(device,slowEvent)==NotificationResult.Retry && slow.Count==1,"unresolved delivery quarantined");
        slow.Completion.SetResult(true);bool slowAccepted=false;for(int i=0;i<40 && !slowAccepted;i++){slowAccepted=await timed.ProcessAsync(device,slowEvent)==NotificationResult.Accepted;if(!slowAccepted)await Task.Delay(10);}Check(slowAccepted && slow.Count==1,"late acceptance reconciled before retry");
        var lateFail=new BlockingSink();var lateProcessor=new NotificationProcessor(lateFail,deliveryTimeout:TimeSpan.FromMilliseconds(40));var lateEvent=Event(Guid.NewGuid());
        Check(await lateProcessor.ProcessAsync(device,lateEvent)==NotificationResult.Retry,"late-failure timeout");lateFail.Completion.SetResult(false);
        for(int i=0;i<40 && lateFail.Count<2;i++){await lateProcessor.ProcessAsync(device,lateEvent);if(lateFail.Count<2)await Task.Delay(10);}Check(lateFail.Count==2,"late failure permits a new attempt after completion");
        var cancelledSink=new BlockingSink();var cancelledProcessor=new NotificationProcessor(cancelledSink,deliveryTimeout:TimeSpan.FromSeconds(1));using var laterCancel=new CancellationTokenSource(30);bool cancelledDuring=false;
        try{await cancelledProcessor.ProcessAsync(device,Event(Guid.NewGuid()),laterCancel.Token);}catch(OperationCanceledException){cancelledDuring=true;}Check(cancelledDuring,"in-flight cancellation propagated");
        Check(await cancelledProcessor.ProcessAsync(device,Event(Guid.NewGuid()))==NotificationResult.Retry && cancelledSink.Count==1,"cancelled in-flight task still quarantined");cancelledSink.Completion.SetResult(false);
        var cancelBlock=new BlockingCancelSink();var cancelGuard=new NotificationProcessor(cancelBlock,deliveryTimeout:TimeSpan.FromMilliseconds(40));var guardedEvent=Event(Guid.NewGuid());
        var guardWatch=System.Diagnostics.Stopwatch.StartNew();var guardResult=await cancelGuard.ProcessAsync(device,guardedEvent).WaitAsync(TimeSpan.FromSeconds(3));Check(guardResult==NotificationResult.Retry && guardWatch.Elapsed<TimeSpan.FromSeconds(2),"blocking cancellation callback exceeded delivery deadline");
        cancelBlock.Delivery.SetResult(true);Check(await cancelGuard.ProcessAsync(device,guardedEvent)==NotificationResult.Retry && cancelBlock.Count==1,"completion must remain quarantined until cancellation callback returns");
        cancelBlock.Release.SetResult(true);await cancelBlock.CallbackDone.Task.WaitAsync(TimeSpan.FromSeconds(3));bool reconciled=false;for(int attempt=0;attempt<40 && !reconciled;attempt++){reconciled=await cancelGuard.ProcessAsync(device,guardedEvent)==NotificationResult.Accepted;if(!reconciled)await Task.Delay(10);}Check(reconciled && cancelBlock.Count==1,"late success not reconciled after callback exits");
        var syncThrow=new SynchronousThrowSink();var syncGuard=new NotificationProcessor(syncThrow,deliveryTimeout:TimeSpan.FromMilliseconds(40));var syncEvent=Event(Guid.NewGuid());
        Check(await syncGuard.ProcessAsync(device,syncEvent).WaitAsync(TimeSpan.FromSeconds(3))==NotificationResult.Retry,"synchronous failure should retry promptly");
        Check(await syncGuard.ProcessAsync(device,syncEvent)==NotificationResult.Retry && syncThrow.Count==1,"sync failure callback must be quarantined");syncThrow.Release.SetResult(true);await syncThrow.CallbackDone.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var externalBlock=new BlockingCancelSink();var externalGuard=new NotificationProcessor(externalBlock,deliveryTimeout:TimeSpan.FromSeconds(2));using var externalCancel=new CancellationTokenSource(40);bool externalCancelled=false;var externalWatch=System.Diagnostics.Stopwatch.StartNew();
        try{await externalGuard.ProcessAsync(device,Event(Guid.NewGuid()),externalCancel.Token).WaitAsync(TimeSpan.FromSeconds(3));}catch(OperationCanceledException){externalCancelled=true;}Check(externalCancelled && externalWatch.Elapsed<TimeSpan.FromSeconds(2),"caller cancellation blocked by sink callback");
        Check(await externalGuard.ProcessAsync(device,Event(Guid.NewGuid()))==NotificationResult.Retry && externalBlock.Count==1,"caller cancellation must quarantine unfinished sink");externalBlock.Delivery.SetResult(false);externalBlock.Release.SetResult(true);await externalBlock.CallbackDone.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var syncBlock=new SyncBlockingSink();var syncProcessor=new NotificationProcessor(syncBlock,deliveryTimeout:TimeSpan.FromMilliseconds(100));var blockedEvent=Event(Guid.NewGuid());
        try {
            var blockedCall=Task.Run(()=>syncProcessor.ProcessAsync(device,blockedEvent));await syncBlock.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check(await blockedCall.WaitAsync(TimeSpan.FromSeconds(3))==NotificationResult.Retry,"synchronous sink must respect deadline");
            Check(await syncProcessor.ProcessAsync(device,blockedEvent).WaitAsync(TimeSpan.FromSeconds(3))==NotificationResult.Retry && syncBlock.Count==1,"synchronous stuck sink must remain quarantined");
        } finally { syncBlock.Release.TrySetResult(true); }
        bool lateSync=false;for(int attempt=0;attempt<100&&!lateSync;attempt++){lateSync=await syncProcessor.ProcessAsync(device,blockedEvent)==NotificationResult.Accepted;if(!lateSync)await Task.Delay(10);}
        Check(lateSync && syncBlock.Count==1,"synchronous sink late success reconciled without duplicate");
        var cancelSync=new SyncBlockingSink();var cancelSyncProcessor=new NotificationProcessor(cancelSync,deliveryTimeout:TimeSpan.FromSeconds(2));using var cancelSyncToken=new CancellationTokenSource();
        try {
            var cancelCall=Task.Run(()=>cancelSyncProcessor.ProcessAsync(device,Event(Guid.NewGuid()),cancelSyncToken.Token));await cancelSync.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));cancelSyncToken.Cancel();bool cancelObserved=false;
            try{await cancelCall.WaitAsync(TimeSpan.FromSeconds(3));}catch(OperationCanceledException){cancelObserved=true;}
            Check(cancelObserved,"caller cancellation must escape synchronous sink");
            Check(await cancelSyncProcessor.ProcessAsync(device,Event(Guid.NewGuid())).WaitAsync(TimeSpan.FromSeconds(3))==NotificationResult.Retry && cancelSync.Count==1,"cancelled synchronous sink remains quarantined");
        } finally { cancelSync.Release.TrySetResult(true); }
        await SessionDeadlineTests.RunAsync();
        await HealthProbeTests.RunAsync();
        await LegacySessionTests.RunAsync();
        Console.WriteLine($"PASS: {checks} synthetic notification checks");
    }
}
