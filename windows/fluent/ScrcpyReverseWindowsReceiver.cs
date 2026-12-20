#nullable enable
using System;
using System.Windows.Threading;
using Wea.Core;

namespace Wea.App;

// One instance per opt-in of an already owned, paired control session.
// Marshal upstream on the owner dispatcher. The dispatcher serializes consent,
// target changes, and this final write; never queue replayable clipboard jobs.
internal sealed class ScrcpyReverseWindowsReceiver
{
    private readonly Dispatcher owner;
    private readonly ScrcpyReverseIngress ingress;
    private readonly Func<ScrcpyReverseState> current;
    private readonly Func<ReverseText, bool> write;

    internal ScrcpyReverseWindowsReceiver(Dispatcher owner, ScrcpyReverseActivation activation,
        Func<ScrcpyReverseState> current)
        : this(owner, activation, current, clip => ReverseClipboardWindowsWrite.Apply(clip.MessageId, clip.Text)) { }

    internal ScrcpyReverseWindowsReceiver(Dispatcher owner, ScrcpyReverseActivation activation,
        Func<ScrcpyReverseState> current, Func<ReverseText, bool> write)
    {
        this.owner = owner;
        this.current = current;
        this.write = write;
        ingress = new(activation);
    }

    internal void Stop()
    {
        owner.VerifyAccess();
        ingress.Retire();
    }

    internal bool Receive(ScrcpyReverseObservation observation, DateTimeOffset now) =>
        owner.CheckAccess() && !owner.HasShutdownStarted &&
        ingress.TryApply(observation, now, current, write);
}
