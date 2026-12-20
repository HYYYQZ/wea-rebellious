using System.Text;

namespace Wea.Notification;

// Legacy v1 line-protocol adapter only. Callers must authenticate and authorize
// the device and protect the entire transport BEFORE constructing this session.
// This type does not create a listener, an ADB forward, or a desktop notifier.
public sealed class LegacyNotificationSession
{
    private static readonly byte[] Ping = Encoding.ASCII.GetBytes("WEA_PING");
    private readonly NotificationProcessor processor;
    private readonly HealthProbeGate sinkHealthy;
    private readonly Guid authenticatedDevice;
    private readonly TimeSpan lineDeadline, writeDeadline;
    private int started;


    // Reuse a single gate for all sessions targeting the same sink so a stuck
    // probe stays quarantined across reconnects.
    public LegacyNotificationSession(NotificationProcessor processor, Guid authenticatedDevice, HealthProbeGate sinkHealthy, TimeSpan? lineDeadline = null, TimeSpan? writeDeadline = null)
    {
        this.processor = processor ?? throw new ArgumentNullException(nameof(processor));
        if (authenticatedDevice == Guid.Empty) throw new ArgumentException("An authenticated device identity is required", nameof(authenticatedDevice));
        this.authenticatedDevice = authenticatedDevice;
        this.sinkHealthy = sinkHealthy ?? throw new ArgumentNullException(nameof(sinkHealthy));
        this.lineDeadline = lineDeadline ?? TimeSpan.FromSeconds(45);
        this.writeDeadline = writeDeadline ?? TimeSpan.FromSeconds(5);
        if (this.lineDeadline < TimeSpan.FromMilliseconds(20) || this.lineDeadline > TimeSpan.FromMinutes(2)) throw new ArgumentOutOfRangeException(nameof(lineDeadline));
        if (this.writeDeadline < TimeSpan.FromMilliseconds(20) || this.writeDeadline > TimeSpan.FromSeconds(30)) throw new ArgumentOutOfRangeException(nameof(writeDeadline));
    }
    // Callers own the streams, enforce connection/idle/deadline limits, close
    // them on any exception or cancellation, and never log raw messages.
    public async Task RunAsync(Stream input, Stream output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!output.CanWrite) throw new ArgumentException("Writable stream required", nameof(output));
        if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("A notification session can only run once");
        var reader = new BoundedNotificationLineReader(input);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reading = Task.Run(() => reader.ReadAsync(cancellationToken));
            var line = await AwaitDeadline(reading, lineDeadline, cancellationToken).ConfigureAwait(false);
            if (line is null) return;
            if (line.AsSpan().SequenceEqual(Ping))
            {
                bool ready;
                try { ready = await sinkHealthy.CheckAsync(cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception) { return; }
                if (!ready) return; // no false PONG; caller closes connection
                await ReplyAsync(output, "WEA_PONG\n", writeDeadline, cancellationToken).ConfigureAwait(false);
                continue;
            }
            var outcome = await processor.ProcessAsync(authenticatedDevice, line, cancellationToken).ConfigureAwait(false);
            if (outcome == NotificationResult.Accepted) await ReplyAsync(output, "accepted\n", writeDeadline, cancellationToken).ConfigureAwait(false);
            else if (outcome == NotificationResult.Rejected) await ReplyAsync(output, "rejected:invalid-notification\n", writeDeadline, cancellationToken).ConfigureAwait(false);
            else
            {
                await ReplyAsync(output, "error:desktop-unavailable\n", writeDeadline, cancellationToken).ConfigureAwait(false);
                return; // old companion retains uncertain delivery for reconnection
            }
        }
    }
    // On timeout/cancellation the caller MUST immediately close its own socket;
    // a Stream that ignores cancellation can otherwise keep a pending operation.
    private static async Task<T> AwaitDeadline<T>(Task<T> operation, TimeSpan deadline, CancellationToken token)
    {
        try { return await operation.WaitAsync(deadline, token).ConfigureAwait(false); }
        catch { _ = operation.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default); throw; }
    }
    private static async Task ReplyAsync(Stream output, string text, TimeSpan deadline, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var bytes = Encoding.ASCII.GetBytes(text);
        var writing = Task.Run(async () => { await output.WriteAsync(bytes.AsMemory(), token).ConfigureAwait(false); await output.FlushAsync(token).ConfigureAwait(false); return true; });
        await AwaitDeadline(writing, deadline, token).ConfigureAwait(false);
    }
}
