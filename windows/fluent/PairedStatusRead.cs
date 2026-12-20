using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Wea.App;

internal static class PairedStatusRead
{
    // Status is read-only and tied to the authenticated channel. Keep the
    // local wait short, but send a longer wire deadline for modest clock skew.
    internal static async Task<T> RequestWithClockMarginAsync<T>(
        Func<TimeSpan, CancellationToken, Task<T>> request, CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(TimeSpan.FromSeconds(4));
        try { return await request(TimeSpan.FromSeconds(15), wait.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (wait.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        { throw new TimeoutException("Timed out waiting for authenticated phone status."); }
    }

    // A successful local host connection does not mean the phone has
    // reconnected and reinstalled its command subscription.
    internal static async Task<bool> WaitForCommandsAsync(Func<bool> isCurrent,
        Func<CancellationToken, Task<bool>> hasSubscriber, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!isCurrent()) return false;
            var subscribed = await hasSubscriber(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!isCurrent()) return false;
            if (subscribed) return true;
            var remaining = timeout - clock.Elapsed;
            if (remaining <= TimeSpan.Zero) return false;
            await Task.Delay(remaining < TimeSpan.FromMilliseconds(250) ? remaining : TimeSpan.FromMilliseconds(250), cancellationToken);
        }
    }

    // This loop must only run idempotent reads on the already authenticated session.
    internal static async Task<T> WaitAsync<T>(Func<bool> isCurrent,
        Func<CancellationToken, Task<T>> requestStatus, Func<T, bool> isReady,
        CancellationToken cancellationToken = default) where T : class
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!isCurrent()) return null;
            T status;
            try { status = await requestStatus(cancellationToken); }
            catch (TimeoutException) { continue; }
            cancellationToken.ThrowIfCancellationRequested();
            if (!isCurrent()) return null;
            if (status is not null && isReady(status)) return status;
        }
        return null;
    }
}
