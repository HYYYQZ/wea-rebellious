using System;
using System.Windows;
using Wea.Core;
using Wea.App;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        void Check(bool valid, string label)
        {
            if (!valid) throw new InvalidOperationException(label);
            Console.WriteLine("PASS " + label);
        }

        var sample = new ReverseText(default, Guid.NewGuid(), 1, DateTimeOffset.UtcNow, "text\r\n\u4e2d\u6587\U0001F642");
        var data = ReverseClipboardWindowsWrite.Build(sample);
        Check((string?)data.GetData(DataFormats.UnicodeText, false) == sample.Text, "Unicode multiline unchanged");
        Check((string?)data.GetData(ReverseClipboardWindowsWrite.OriginFormat, false) == sample.MessageId.ToString("N"),
            "origin marker included in same object");
        Check(data.GetDataPresent(ReverseClipboardWindowsWrite.ExclusionFormat, false), "existing outbound listener can see exclusion mark");
        var copy = ReverseClipboardWindowsWrite.Build(sample with { MessageId = Guid.NewGuid() });
        Check(!Equals(data.GetData(ReverseClipboardWindowsWrite.OriginFormat, false), copy.GetData(ReverseClipboardWindowsWrite.OriginFormat, false)), "identical text does not share message identity");
        foreach (var invalid in new[] { sample with { MessageId = Guid.Empty }, sample with { Text = "" } })
        {
            bool rejected = false;
            try { ReverseClipboardWindowsWrite.Build(invalid); } catch (ArgumentException) { rejected = true; }
            Check(rejected, "invalid message cannot construct clipboard object");
        }

        var activation = new ScrcpyReverseActivation(new ReverseScope(Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid());
        var state = new ScrcpyReverseState(activation, true, true);
        var now = DateTimeOffset.UtcNow;
        var event1 = new ScrcpyReverseObservation(activation, sample with { Scope=activation.Scope, ExpiresAt=now.AddSeconds(2) },
            ReverseOrigin.VerifiedUserCopy, false, true);
        DataObject? update = null;
        int writes = 0;
        var receiver = new ScrcpyReverseWindowsReceiver(System.Windows.Threading.Dispatcher.CurrentDispatcher,
            activation, () => state, clip => { writes++; update = ReverseClipboardWindowsWrite.Build(clip); return true; });
        Check(!System.Threading.Tasks.Task.Run(() => receiver.Receive(event1, now)).GetAwaiter().GetResult()
            && writes == 0, "foreign thread cannot write or consume a scrcpy frame");
        Check(receiver.Receive(event1, now) && writes == 1 &&
            update?.GetDataPresent(ReverseClipboardWindowsWrite.ExclusionFormat, false) == true &&
            update.GetData(ReverseClipboardWindowsWrite.OriginFormat, false) is string,
            "scoped scrcpy frame produces one tagged Windows clipboard update");
        state = state with { UserEnabled = false };
        var next = event1 with { Clip = event1.Clip with { Sequence = 2, MessageId = Guid.NewGuid() } };
        Check(!receiver.Receive(next, now) && writes == 1, "revocation prevents OS writer call on dispatcher");
        state = state with { UserEnabled = true };
        receiver.Stop();
        Check(!receiver.Receive(next, now) && writes == 1, "closed control session cannot write even with opt-in switched back");
    }
}