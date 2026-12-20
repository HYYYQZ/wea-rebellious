using System.IO;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Input;

static class Program
{
    const string Paragraph="第一行🙂\r\nline two\n第三行";
    [STAThread] static void Main(string[] args)
    {
        if (args.Length==2 && args[0]=="--reverse-probe") { Environment.ExitCode=WriteReverseProbe(args[1]); return; }
        if (args.Length==2 && args[0]=="--pipe-probe") { Environment.ExitCode=Probe(args[1]); return; }
        var payloadType=Assembly.Load("WEA").GetType("Wea.Fluent.AppWindowDraftPayload",throwOnError:true)!;
        var encode=payloadType.GetMethod("Encode",BindingFlags.Static|BindingFlags.NonPublic)!;
        byte[] Payload(string input)=>(byte[])encode.Invoke(null,new object[]{input});
        const string paragraph=Paragraph;
        Check(System.Text.Encoding.UTF8.GetString(Payload(paragraph)!)==paragraph,"entire paragraph travels as one UTF-8 payload");
        Check(Payload(new string('x',65536))!.Length==65536 && Payload(new string('x',65537))==null &&
            Payload(new string('界',21846))==null,"byte budget rejects instead of clipping");
        Check(Payload("")==null && Payload("abc\0def")==null && Payload("\ud800")==null,"empty, embedded NUL and invalid UTF-16 rejected");
        var channelType=Assembly.Load("WEA").GetType("Wea.Fluent.AppWindowDraftChannel",throwOnError:true)!;
        object Channel(MemoryStream output, byte[] ack)=>Activator.CreateInstance(channelType,new object[]{output,new MemoryStream(ack)})!;
        string Submit(object pipe, bool current=true)=>GetAwaiterResultText((Task)channelType.GetMethod("SubmitAsync",BindingFlags.Instance|BindingFlags.NonPublic)!
            .Invoke(pipe,new object[]{paragraph,(Func<bool>)(()=>current),CancellationToken.None})!);
        string Confirm(object pipe, bool current=true)=>GetAwaiterResultText((Task)channelType.GetMethod("ConfirmAsync",BindingFlags.Instance|BindingFlags.NonPublic)!
            .Invoke(pipe,new object[]{(Func<bool>)(()=>current),CancellationToken.None})!);
        var editorType = Assembly.Load("WEA").GetType("Wea.Fluent.AppWindowLocalDraft", true)!;
        var pasteThenConfirm = editorType.GetMethod("PasteThenConfirmAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        Task<(bool Queued, bool Confirmed, string Notice)> Sequence(
            string draft, Func<bool> current,
            Func<string, Func<bool>, Task<(string Notice, bool Queued)>> paste,
            Func<Func<bool>, Task<bool>> confirm) =>
            (Task<(bool Queued, bool Confirmed, string Notice)>)pasteThenConfirm.Invoke(null, new object[]{draft, current, paste, confirm})!;
        var actions = new List<string>();
        var waitingForPaste = new TaskCompletionSource<(string Notice, bool Queued)>();
        Task<bool> Enter(Func<bool> current) { actions.Add("enter"); return Task.FromResult(current()); }
        var pending = Sequence(paragraph, () => true, (draft, _) =>
        {
            actions.Add(draft);
            return waitingForPaste.Task;
        }, Enter);
        Check(actions.SequenceEqual(new[]{paragraph}) && !pending.IsCompleted,"Ctrl+Enter waits for paste receipt before sending Enter");
        waitingForPaste.SetResult(("", true));
        Check(pending.GetAwaiter().GetResult().Confirmed && actions.SequenceEqual(new[]{paragraph,"enter"}),
            "Ctrl+Enter queues one complete paragraph followed by one Enter");
        actions.Clear();
        Check(Sequence(paragraph, () => true, (_, _) => Task.FromResult(("paste failure", false)), Enter)
            .GetAwaiter().GetResult() == (false, false, "paste failure") && actions.Count == 0,
            "rejected or uncertain paste cannot trigger Enter");
        bool active = true;
        Check(Sequence(paragraph, () => active, (_, _) =>
            { active = false; return Task.FromResult(("", true)); }, Enter)
            .GetAwaiter().GetResult() == (true, false, null) && actions.Count == 0,
            "revoked focus or changed draft between paste and Enter stops confirmation");
        Check(Sequence("", () => true, (_, _) => throw new Exception("empty draft must not paste"), Enter)
            .GetAwaiter().GetResult() == (false, true, null) && actions.SequenceEqual(new[]{"enter"}),
            "empty Ctrl+Enter still confirms Android text without repasting");
        var reverseType=Assembly.Load("WEA").GetType("Wea.Fluent.ScrcpyReversePipe",true)!;
        var reverseRead=reverseType.GetMethod("ReadAsync",BindingFlags.Static|BindingFlags.NonPublic)!;
        byte[] ReverseFrame(ulong id, byte[] data, string tag="WEAR", uint? declared=null)
        {
            var frame=new byte[16+data.Length];
            System.Text.Encoding.ASCII.GetBytes(tag).CopyTo(frame,0);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(4,8),id);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(12,4),declared??(uint)data.Length);
            data.CopyTo(frame,16);
            return frame;
        }
        var reverseSeen=new List<(ulong, string)>();
        void ReadReverse(Stream input, Func<bool> current)
        {
            reverseSeen.Clear();
            Func<ulong,string,Task> receive=(id, value)=>{reverseSeen.Add((id,value));return Task.CompletedTask;};
            ((Task)reverseRead.Invoke(null,new object[]{input,current,receive,CancellationToken.None})!).GetAwaiter().GetResult();
        }
        var reverseText=System.Text.Encoding.UTF8.GetBytes(paragraph);
        ReadReverse(new MemoryStream(ReverseFrame(1,reverseText).Concat(ReverseFrame(2,reverseText)).ToArray()),()=>true);
        Check(reverseSeen.SequenceEqual(new[]{(1UL,paragraph),(2UL,paragraph)}),"reverse stream keeps Unicode and distinct identities");
        ReadReverse(new MemoryStream(ReverseFrame(1,reverseText).Concat(ReverseFrame(1,reverseText)).ToArray()),()=>true);
        Check(reverseSeen.Count==1,"duplicate sequence retires reverse stream");
        foreach(byte[] invalidReverse in new[]{
            ReverseFrame(1,new byte[]{0xff}), ReverseFrame(1,new byte[]{0}), ReverseFrame(1,Array.Empty<byte>(),declared:65537),
            ReverseFrame(1,reverseText,"WEA1"), ReverseFrame(1,reverseText,declared:(uint)reverseText.Length+1)})
        {
            ReadReverse(new MemoryStream(invalidReverse),()=>true);
            Check(reverseSeen.Count==0,"invalid reverse frame does not reach writer");
        }
        using(var disabledReverse=new MemoryStream(ReverseFrame(1,reverseText)))
        {
            ReadReverse(disabledReverse,()=>false);
            Check(reverseSeen.Count==0 && disabledReverse.Position==0,"disabled control session never reads a frame");
        }
        int liveChecks=0;
        ReadReverse(new MemoryStream(ReverseFrame(1,reverseText)),()=>++liveChecks<3);
        Check(reverseSeen.Count==0,"revocation during read stops publication");

        using var enterFrames=new MemoryStream();
        var enter = Channel(enterFrames,new byte[]{87,69,65,50,0,0,0,1,1});
        Check(Confirm(enter,false)=="Refused" && enterFrames.Length==0,"stale confirm writes nothing");
        Check(Confirm(enter)=="Queued" && enterFrames.ToArray().SequenceEqual(new byte[]{87,69,65,50,0,0,0,1,0,0,0,0}),
            "confirm uses one fixed command with no draft or modifiers on the private pipe");
        string Opt(object pipe, long activation, string endpoint, bool current=true) =>
            GetAwaiterResultText((Task)channelType.GetMethod("ConfigureReverseAsync", BindingFlags.Instance|BindingFlags.NonPublic)!
                .Invoke(pipe,new object[]{activation,endpoint,(Func<bool>)(()=>current),CancellationToken.None})!);
        string reverseName="wea-reverse-"+Guid.NewGuid().ToString("N");
        using var reversePermissionFrames=new MemoryStream();
        var permission=Channel(reversePermissionFrames,new byte[]{87,69,65,51,0,0,0,1,1,87,69,65,51,0,0,0,2,1});
        Check(Opt(permission,33,"bad-pipe")=="Refused" && reversePermissionFrames.Length==0,
            "opt-in can only name the exact dedicated local pipe shape");
        Check(Opt(permission,33,reverseName,false)=="Refused" && reversePermissionFrames.Length==0,
            "expired consent cannot send an enable command");
        Check(Opt(permission,33,reverseName)=="Queued" && reversePermissionFrames.Length==64,
            "one opt-in writes a bounded control frame");
        var control=reversePermissionFrames.ToArray();
        Check(control.AsSpan(0,4).SequenceEqual("WEA3"u8) &&
            System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(control.AsSpan(12,8))==33 &&
            System.Text.Encoding.ASCII.GetString(control[20..])==reverseName,
            "opt-in serializes only generation and private endpoint, without clipboard contents");
        Check(Opt(permission,0,null)=="Queued" &&
            reversePermissionFrames.ToArray()[64..].SequenceEqual(new byte[]{87,69,65,51,0,0,0,2,0,0,0,0}),
            "revoke sends a distinct empty activation frame");

        using var staleAck=new MemoryStream();
        var pasteAck=Channel(staleAck,new byte[]{87,69,65,49,0,0,0,1,1});
        Check(Confirm(pasteAck)=="Unknown" && Confirm(pasteAck)=="Refused" && staleAck.Length==12,
            "paste ACK cannot confirm Enter; no replay after uncertain delivery");
        using var frames=new MemoryStream();
        var good=Channel(frames,new byte[]{87,69,65,49,0,0,0,1,1});
        Check(Submit(good,false)=="Refused" && frames.Length==0,"stale target writes nothing");
        Check(Submit(good)=="Queued" && frames.ToArray()[12..].SequenceEqual(Payload(paragraph)),"one exact paragraph frame with matching queue receipt");
        using var unmatched=new MemoryStream();
        var wrong=Channel(unmatched,new byte[]{87,69,65,49,0,0,0,2,1});
        Check(Submit(wrong)=="Unknown","wrong sequence cannot confirm queue");
        long oldLength=unmatched.Length;
        Check(Submit(wrong)=="Refused" && unmatched.Length==oldLength,"unknown receipt retires channel without resending");
        using var truncated=new MemoryStream();
        Check(Submit(Channel(truncated,new byte[]{87,69}))=="Unknown","truncated receipt is not success");
        var pipeType=Assembly.Load("WEA").GetType("Wea.Fluent.AppWindowDraftPipe",throwOnError:true)!;
        IDisposable Pipe()=>(IDisposable)Activator.CreateInstance(pipeType)!;
        string Name(IDisposable pipe)=>(string)pipeType.GetProperty("Name",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(pipe)!;
        object Connect(IDisposable pipe, System.Diagnostics.Process process,bool current=true)
        {
            var connect=(Task)pipeType.GetMethod("ConnectAsync",BindingFlags.Instance|BindingFlags.NonPublic)!
                .Invoke(pipe,new object[]{process,(Func<bool>)(()=>current),CancellationToken.None})!;
            connect.GetAwaiter().GetResult();
            return connect.GetType().GetProperty("Result")!.GetValue(connect);
        }
        System.Diagnostics.Process Launch(string pipeName,string probe="--pipe-probe")
        {
            var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
            { UseShellExecute=false, CreateNoWindow=true };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
            start.ArgumentList.Add(probe); start.ArgumentList.Add(pipeName);
            return System.Diagnostics.Process.Start(start)!;
        }
        using(var listener=Pipe())
        using(var child=Launch(Name(listener)))
        {
            var verified=Connect(listener,child);
            Check(verified!=null && Submit(verified)=="Queued","owned process receives exact payload on real Windows pipe");
            Check(child.WaitForExit(4000) && child.ExitCode==0,"child finishes after one exact paragraph");
        }
        using(var listener=Pipe())
        using(var wrongPeer=Launch(Name(listener)))
        using(var self=System.Diagnostics.Process.GetCurrentProcess())
        {
            Check(Connect(listener,self)==null,"different process PID cannot acquire channel");
            Check(wrongPeer.WaitForExit(4000) && wrongPeer.ExitCode==3,"unexpected client sees disconnect without payload");
        }
        using(var listener=Pipe())
        using(var self=System.Diagnostics.Process.GetCurrentProcess())
            Check(Connect(listener,self,false)==null,"stale target does not wait for connection");

        var receiveOwned=reverseType.GetMethod("ReceiveOwnedAsync",BindingFlags.Static|BindingFlags.NonPublic)!;
        IDisposable ReverseListener()=>(IDisposable)Activator.CreateInstance(pipeType,BindingFlags.Instance|BindingFlags.NonPublic,
            null,new object[]{true},null)!;
        void ReadFromOwned(IDisposable endpoint,System.Diagnostics.Process child)
        {
            reverseSeen.Clear();
            Func<ulong,string,Task> sink=(id,text)=>{reverseSeen.Add((id,text));return Task.CompletedTask;};
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(5));
            ((Task)receiveOwned.Invoke(null,new object[]{endpoint,child,(Func<bool>)(()=>true),sink,deadline.Token})!)
                .GetAwaiter().GetResult();
        }
        using(var listener=ReverseListener())
        using(var child=Launch(Name(listener),"--reverse-probe"))
        {
            ReadFromOwned(listener,child);
            Check(child.WaitForExit(4000) && child.ExitCode==0 && reverseSeen.SequenceEqual(new[]{(1UL,paragraph)}),
                "owned child reverse text arrives through an authenticated real Windows pipe");
        }
        using(var listener=ReverseListener())
        using(var child=Launch(Name(listener),"--reverse-probe"))
        using(var self=System.Diagnostics.Process.GetCurrentProcess())
        {
            ReadFromOwned(listener,self);
            Check(child.WaitForExit(4000) && reverseSeen.Count==0,"wrong PID cannot deliver a reverse clip");
        }


        var nativeReverse=Environment.GetEnvironmentVariable("WEA_TEST_NATIVE_REVERSE_PROBE");
        if (!string.IsNullOrEmpty(nativeReverse))
        {
            using var commands=Pipe();
            var start=new System.Diagnostics.ProcessStartInfo(nativeReverse) { UseShellExecute=false,CreateNoWindow=true };
            start.Environment["WEA_DRAFT_PIPE"]=Name(commands);
            using var child=System.Diagnostics.Process.Start(start)!;
            var channel=Connect(commands,child);
            Check(channel!=null,"WEA verifies the native child before granting reverse consent");
            for (int activation=1;activation<=2;activation++)
            {
                using var inbox=ReverseListener();
                var actual=new TaskCompletionSource<(ulong,string)>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                Func<ulong,string,Task> sink=(id,text)=>{actual.TrySetResult((id,text));return Task.CompletedTask;};
                Task read=(Task)receiveOwned.Invoke(null,new object[]{inbox,child,(Func<bool>)(()=>true),sink,deadline.Token})!;
                Check(Opt(channel,activation,Name(inbox))=="Queued","native activation opens the verified parent-owned reverse endpoint");
                Check(actual.Task.Wait(TimeSpan.FromSeconds(3)) && actual.Task.Result==(1UL,"\u4e2d\ud83d\ude42\nx"),
                    "actual C writer and WEA reader exchange exact UTF-8 via a Windows named pipe");
                Check(Opt(channel,0,null)=="Queued","native disables and closes the reverse endpoint on request");
                Check(read.Wait(TimeSpan.FromSeconds(3)),"revocation ends the old native stream before re-arm");
            }
            Check(child.WaitForExit(4000) && child.ExitCode==0,"native sends both generation changes and both revocations");
        }
        var nativeProbe=Environment.GetEnvironmentVariable("WEA_TEST_NATIVE_DRAFT_PROBE");
        if (!string.IsNullOrEmpty(nativeProbe))
        {
            using var listener=Pipe();
            var start=new System.Diagnostics.ProcessStartInfo(nativeProbe) { UseShellExecute=false,CreateNoWindow=true };
            start.Environment["WEA_DRAFT_PIPE"]=Name(listener);
            using var native=System.Diagnostics.Process.Start(start)!;
            var channel=Connect(listener,native);
            Check(channel!=null,"managed host authenticated actual native C reader");
            var submit=(Task)channelType.GetMethod("SubmitAsync",BindingFlags.Instance|BindingFlags.NonPublic)!
                .Invoke(channel,new object[]{"\u4e2d\ud83d\ude00\r\nline",(Func<bool>)(()=>true),CancellationToken.None})!;
            Check(GetAwaiterResultText(submit)=="Queued","managed WEA frame accepted by native paste-only path");
            Check(Confirm(channel)=="Queued","same authenticated scrcpy child queued an ordinary Android Enter");
            listener.Dispose();
            Check(native.WaitForExit(4500) && native.ExitCode==0,"native peer saw one paste and one unmodified Enter down/up pair");
        }
        var launcher=Assembly.Load("WEA").GetType("Wea.Core.ScrcpyApplicationLauncher",true)!;
        var withDraft=launcher.GetMethod("WithLocalDraft",BindingFlags.Static|BindingFlags.NonPublic)!;
        var manifest=Path.GetTempFileName();
        try
        {
            var hasEnter=launcher.GetMethod("DeclaresDraftEnter",BindingFlags.Static|BindingFlags.NonPublic)!;
            File.WriteAllText(manifest,"{\"localDraftPipe\":true}");
            Check(!(bool)hasEnter.Invoke(null,new object[]{manifest})!,"old draft runtime cannot receive Enter command");
            File.WriteAllText(manifest,"{\"localDraftPipe\":true,\"localDraftEnter\":true}");
            Check((bool)hasEnter.Invoke(null,new object[]{manifest})!,"Enter requires explicit verified-runtime capability");
            var hasReverse=launcher.GetMethod("DeclaresDraftReverse",BindingFlags.Static|BindingFlags.NonPublic)!;
            bool ReverseCapability(string json)
            {
                File.WriteAllText(manifest,json);
                return (bool)hasReverse.Invoke(null,new object[]{manifest})!;
            }
            Check(!ReverseCapability("{\"localDraftPipe\":true,\"localDraftEnter\":true}") &&
                !ReverseCapability("{\"pairedReverseClipboard\":true}") &&
                ReverseCapability("{\"localDraftPipe\":true,\"pairedReverseClipboard\":true}"),
                "old package cannot display the live reverse switch");

            var prettyName="wea-draft-"+Guid.NewGuid().ToString("N");
            bool Bound(string flag,string name)
            {
                File.WriteAllText(manifest,flag);
                var start=new System.Diagnostics.ProcessStartInfo { UseShellExecute=false };
                start.Environment.Remove("WEA_DRAFT_PIPE");
                withDraft.Invoke(null,new object[]{start,manifest,name});
                return start.Environment.TryGetValue("WEA_DRAFT_PIPE",out var actual)&&actual==prettyName;
            }
            Check(Bound("{\"localDraftPipe\":true}",prettyName),"declared verified preview runtime receives only the pipe name");
            Check(!Bound("{}",prettyName)&&!Bound("[]",prettyName)&&!Bound("{broken",prettyName)&&!Bound("{\"localDraftPipe\":false}",prettyName)&&
                  !Bound("{\"localDraftPipe\":true}",prettyName+"x"),"ordinary manifest and invalid address cannot enable draft transport");
        }
        finally { File.Delete(manifest); }

        var package=Environment.GetEnvironmentVariable("WEA_TEST_DRAFT_PACKAGE");
        if (!string.IsNullOrEmpty(package))
        {
            var check=launcher.GetMethod("VerifyScrcpyPackage",BindingFlags.Static|BindingFlags.Public)!;
            string runtime=Path.Combine(package,"scrcpy");
            string policy=Path.Combine(package,"scrcpy-test-manifest.json");
            bool Verified(string dir)=>(bool)check.Invoke(null,new object[]{dir,policy})!;
            Check(Verified(runtime),"candidate passes the production scrcpy hash gate");
            var shadow=Directory.CreateTempSubdirectory("wea-draft-gate-").FullName;
            try
            {
                foreach(var file in Directory.EnumerateFiles(runtime))
                    File.Copy(file,Path.Combine(shadow,Path.GetFileName(file)));
                var exe=Path.Combine(shadow,"scrcpy.exe");
                File.Delete(exe);
                Check(!Verified(shadow),"missing scrcpy client fails the gate");
                File.WriteAllBytes(exe,new byte[]{0,1,2,3});
                Check(!Verified(shadow),"replaced scrcpy client fails the gate");
            }
            finally { Directory.Delete(shadow,true); }
        }

        var type = Assembly.Load("WEA").GetType("Wea.Fluent.AppWindowLocalDraft", throwOnError:true)!;
        var guard=type.GetMethod("GetEditorCommand",BindingFlags.Static|BindingFlags.NonPublic)!;
        string Command(Key key,ModifierKeys mods=ModifierKeys.None,bool composing=false,bool repeat=false) =>
            guard.Invoke(null,new object[]{key,mods,composing,repeat})!.ToString()!;
        Check(Command(Key.Enter)=="None" && Command(Key.Enter,repeat:true)=="None" && Command(Key.Escape)=="Hide","bare Enter remains native multiline input; Escape hides");
        Check(Command(Key.Enter,ModifierKeys.Shift)=="PasteDraft" && Command(Key.Enter,ModifierKeys.Control)=="ForwardAndroidEnter",
            "Shift+Enter and Ctrl+Enter are distinct intents");
        Check(Command(Key.Enter,ModifierKeys.Shift,true)=="None" && Command(Key.Enter,ModifierKeys.Control,true)=="None" &&
            Command(Key.Escape,composing:true)=="None" && Command(Key.ImeProcessed,ModifierKeys.Control)=="None","native IME receives composition keys");
        Check(Command(Key.Enter,ModifierKeys.Shift,repeat:true)=="IgnoreRepeat" && Command(Key.Enter,ModifierKeys.Control,repeat:true)=="IgnoreRepeat",
            "holding a submit shortcut is consumed without repetition");
        Check(Command(Key.Enter,ModifierKeys.Alt)=="None" && Command(Key.Enter,ModifierKeys.Control|ModifierKeys.Shift)=="None",
            "other modifiers never request send or paste");
        object Create()=>Activator.CreateInstance(type,BindingFlags.Instance|BindingFlags.NonPublic,null,new object[]{IntPtr.Zero},null)!;
        TextBox Editor(object draft)=>(TextBox)type.GetField("editor",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(draft)!;
        var normalize=type.GetMethod("NormalizeEditorKey",BindingFlags.Static|BindingFlags.NonPublic)!;
        Key Normalized(bool composing)=> (Key)normalize.Invoke(null,new object[]{Key.ImeProcessed,Key.Enter,ModifierKeys.Control,composing})!;
        Check(Normalized(false)==Key.Enter && Normalized(true)==Key.ImeProcessed,"IME-wrapped Enter reaches shortcut only after composition");
        var first=Create(); var second=Create(); var edit=Editor(first);
        var pos=Assembly.Load("WEA").GetType("Wea.Fluent.AppWindowPlacement",true)!;
        var make=pos.GetMethod("CreateDraft",BindingFlags.Static|BindingFlags.NonPublic)!;
        var save=pos.GetMethod("Save",BindingFlags.Instance|BindingFlags.NonPublic)!;
        var load=pos.GetMethod("Load",BindingFlags.Instance|BindingFlags.NonPublic)!;
        var restore=pos.GetMethod("Restore",BindingFlags.Instance|BindingFlags.NonPublic)!;
        var placementFixture=Directory.CreateTempSubdirectory("wea-draft-placement-").FullName;
        var device=Guid.NewGuid();
        object Placement(Guid id,bool mirror)=>make.Invoke(null,new object[]{id,"example.reader",mirror,placementFixture})!;
        var bounds = new System.Drawing.Rectangle(-900,60,360,170);
        save.Invoke(Placement(device,false),new object[]{bounds});
        var saved=load.Invoke(Placement(device,false),null)!;
        Check(saved!=null && load.Invoke(Placement(device,true),null)==null &&
            load.Invoke(Placement(Guid.NewGuid(),false),null)==null,
            "draft position persists across sessions, isolated by device and window type");
        var area=new[]{new System.Drawing.Rectangle(0,0,1920,1080)};
        var restored=(System.Drawing.Rectangle)restore.Invoke(Placement(device,false),new object[]{saved,bounds,area,0})!;
        Check(area[0].Contains(restored),"remembered position remains reachable after a monitor is removed");
        var bindings=Assembly.Load("WEA").GetType("Wea.Fluent.AppWindowDraftBindings",true)!;
        var bindFile=Path.Combine(Directory.CreateTempSubdirectory("wea-draft-keys-").FullName,"keys");
        object Keys()=>Activator.CreateInstance(bindings,BindingFlags.Instance|BindingFlags.NonPublic,null,new object[]{bindFile},null)!;
        bool Swap(object prefs,int action,int slot)=>(bool)bindings.GetMethod("Change",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(prefs,new object[]{action,slot})!;
        string Mapped(object prefs,ModifierKeys mods,bool composing=false,bool repeat=false)=>
            type.GetMethod("ResolveCommand",BindingFlags.Static|BindingFlags.NonPublic)!
                .Invoke(null,new object[]{Key.Enter,mods,composing,repeat,prefs})!.ToString()!;
        Check(Swap(Keys(),2,0) && Mapped(Keys(),ModifierKeys.None)=="ForwardAndroidEnter" &&
            Mapped(Keys(),ModifierKeys.Control)=="InsertNewline" && Mapped(Keys(),ModifierKeys.Shift)=="PasteDraft",
            "reassigning Enter swaps bindings and persists each distinct action");
        Check(Mapped(Keys(),ModifierKeys.None,composing:true)=="None" &&
            Mapped(Keys(),ModifierKeys.None,repeat:true)=="IgnoreRepeat","custom action preserves IME and repeat protection");
        File.WriteAllBytes(bindFile,new byte[]{2,2,0});
        Check(Mapped(Keys(),ModifierKeys.None)=="None" && Mapped(Keys(),ModifierKeys.Control)=="ForwardAndroidEnter",
            "invalid shortcut file restores safe defaults");
        var nav=Assembly.Load("WEA").GetType("Wea.Fluent.AppWindowNavigation",true)!;
        var command=nav.GetMethod("BuildShellCommand",BindingFlags.Static|BindingFlags.NonPublic)!;
        var clearKey=Enum.Parse(nav.GetNestedType("NavigationKey",BindingFlags.NonPublic)!,"DraftClear");
        string ClearOn(bool mirror,int id)=>(string)command.Invoke(null,new object[]{mirror,id,clearKey,null})!;
        var clear12=ClearOn(false,12);
        Check(clear12.Contains("grep -q keycombination &&") &&
            clear12.EndsWith("input -d 12 keycombination KEYCODE_CTRL_LEFT KEYCODE_A && input -d 12 keyevent KEYCODE_DEL") &&
            ClearOn(false,0)==null && ClearOn(true,12)==null,
            "manual Android clear requires supported select-all then delete on the same confirmed display");
        var headerButton=type.GetMethod("HeaderButton",BindingFlags.Static|BindingFlags.NonPublic)!;
        var iconButton=(Button)headerButton.Invoke(null,new object[]{"fixture","M4,4 L16,16 M16,4 L4,16"})!;
        var glyph=(System.Windows.Shapes.Path)iconButton.Content;
        Check(iconButton.Width==30 && iconButton.Height==26 && glyph.Width==11 && glyph.Height==11 &&
            glyph.StrokeThickness==1.9 && glyph.StrokeStartLineCap==System.Windows.Media.PenLineCap.Round &&
            glyph.StrokeEndLineCap==System.Windows.Media.PenLineCap.Round && glyph.StrokeLineJoin==System.Windows.Media.PenLineJoin.Round,
            "header keeps full click target with compact rounded glyphs");
        Editor(first).ApplyTemplate();
        Check(((TextBox)type.GetField("editor",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(first)!)
                .Template.FindName("PART_ContentHost",Editor(first)) is ScrollViewer,
            "plain editor retains its WPF content host without a focus underline");
        var panel=(System.Windows.Window)first;
        var note=(TextBlock)type.GetField("notice",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(first)!;
        var timer=(System.Windows.Threading.DispatcherTimer)type.GetField("noticeTimer",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(first)!;
        Check(panel.AllowsTransparency && panel.WindowStyle==System.Windows.WindowStyle.None &&
            !panel.ShowInTaskbar && note.Visibility==System.Windows.Visibility.Collapsed,
            "owned editor starts with frameless card and no visible status strip");
        Check((type.GetField("KeyboardHint",BindingFlags.Static|BindingFlags.NonPublic)!.GetRawConstantValue() as string)?.Contains("Shift+Enter")==true,
            "keyboard hover help includes the paste shortcut");
        note.Text="synthetic error"; note.Visibility=System.Windows.Visibility.Visible; timer.Start();
        type.GetMethod("ClearNotice",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(first,null);
        Check(note.Text.Length==0 && note.Visibility==System.Windows.Visibility.Collapsed && !timer.IsEnabled,
            "error expiry removes the status row without restarting the timer");
        bool Composing(object draft)=>(bool)type.GetField("composing",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(draft)!;
        void Ime(System.Windows.RoutedEvent route, bool handled)
        {
            var composition = new TextComposition(InputManager.Current,edit,"\u4e2d");
            edit.RaiseEvent(new TextCompositionEventArgs(InputManager.Current.PrimaryKeyboardDevice,composition)
                { RoutedEvent=route, Handled=handled });
        }
        Ime(TextCompositionManager.PreviewTextInputStartEvent,false);
        Check(Command(Key.Enter,ModifierKeys.Shift,Composing(first))=="None","IME composition keeps Shift+Enter from submitting a candidate");
        Ime(TextCompositionManager.PreviewTextInputUpdateEvent,false);
        Check(Composing(first),"candidate update does not prematurely enable submit");
        Ime(TextCompositionManager.PreviewTextInputEvent,true);
        Check(!Composing(first) && Command(Key.Enter,ModifierKeys.Shift,Composing(first))=="PasteDraft",
            "first Shift+Enter after handled IME commit submits without Ctrl+Enter");
        edit.Text="汉字🙂\nsecond line";
        Check(edit.AcceptsReturn && edit.IsUndoEnabled && Editor(second).Text.Length==0,"native multiline undo and independent in-memory drafts");
        Check(edit.Text=="汉字🙂\nsecond line","Unicode and multiline remain intact");
        var clear=type.GetMethod("ClearQueuedDraft",BindingFlags.Instance|BindingFlags.NonPublic)!;
        var revision=type.GetField("revision",BindingFlags.Instance|BindingFlags.NonPublic)!;
        long Version(object draft)=>(long)revision.GetValue(draft)!;
        bool Clear(object draft,long version,bool queued)=>(bool)clear.Invoke(draft,new object[]{version,queued})!;
        long pendingVersion=Version(first);
        Check(!Clear(first,pendingVersion,false) && edit.Text.Length>0,"failed or unknown submit retains the draft");
        edit.AppendText(" newer edit");
        Check(!Clear(first,pendingVersion,true) && edit.Text.EndsWith(" newer edit"),"queue receipt cannot erase text edited while waiting");
        Check(Clear(first,Version(first),true) && edit.Text.Length==0 && !edit.CanUndo && edit.IsUndoEnabled,
            "accepted draft clears text and undo while keeping editor usable");
        edit.Text="owner is closing";
        var restorePrevious=type.GetMethod("RestoreDraft",BindingFlags.Instance|BindingFlags.NonPublic)!;
        restorePrevious.Invoke(first,null);
        Check(edit.Text.EndsWith(" newer edit"),"restore returns the last queued draft without submitting");
        restorePrevious.Invoke(first,null);
        Check(edit.Text=="owner is closing","restoring does not discard an unsent draft");
        var close=type.GetMethod("CloseWithOwner",BindingFlags.Instance|BindingFlags.NonPublic)!;
        close.Invoke(first,null); close.Invoke(second,null);
        Check(edit.Text.Length==0 && !edit.CanUndo,"owner close clears draft and undo history");
    }
    static int WriteReverseProbe(string name)
    {
        try
        {
            using var peer=new System.IO.Pipes.NamedPipeClientStream(".",name,System.IO.Pipes.PipeDirection.Out);
            peer.Connect(2500);
            byte[] utf=System.Text.Encoding.UTF8.GetBytes(Paragraph);
            var header=new byte[16];
            "WEAR"u8.CopyTo(header);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(4),1);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(12),utf.Length);
            peer.Write(header);
            peer.Write(utf);
            peer.Flush();
            return 0;
        }
        catch(IOException) { return 3; }
        catch(TimeoutException) { return 4; }
    }

    static int Probe(string name)
    {
        try
        {
            using var peer=new System.IO.Pipes.NamedPipeClientStream(".",name,System.IO.Pipes.PipeDirection.InOut);
            peer.Connect(2500);
            var header=new byte[12]; peer.ReadExactly(header);
            var size=System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8));
            if (size<=0 || size>65536 || !header.AsSpan(0,4).SequenceEqual("WEA1"u8)) return 2;
            var bytes=new byte[size]; peer.ReadExactly(bytes);
            if (System.Text.Encoding.UTF8.GetString(bytes)!=Paragraph) return 2;
            peer.Write(header,0,8); peer.WriteByte(1); peer.Flush();
            return 0;
        }
        catch(IOException) { return 3; }
        catch(TimeoutException) { return 4; }
    }

    static string GetAwaiterResultText(Task task)
    {
        task.GetAwaiter().GetResult();
        return task.GetType().GetProperty("Result")!.GetValue(task)!.ToString()!;
    }
    static void Check(bool ok,string label) { if(!ok) throw new Exception(label); Console.WriteLine("PASS "+label); }
}
