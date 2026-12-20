#if WEA_LOCAL_DRAFT_PREVIEW
#nullable enable annotations
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Wea.Fluent;

// The name is a rendezvous point, not an authorization token.
// No application frame crosses the pipe until Windows identifies the owned child.
internal sealed class AppWindowDraftPipe : IDisposable
{
    private readonly NamedPipeServerStream pipe;
    private int accepted;
    internal string Name { get; }

    public AppWindowDraftPipe() : this(false) { }

    internal AppWindowDraftPipe(bool reverse)
    {
        Name = (reverse ? "wea-reverse-" : "wea-draft-") + Guid.NewGuid().ToString("N");
        pipe = new NamedPipeServerStream(Name, reverse ? PipeDirection.In : PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            inBufferSize: reverse ? 65552 : 4096, outBufferSize: 4096);
    }

    internal async Task<AppWindowDraftChannel?> ConnectAsync(Process child, Func<bool> current, CancellationToken stop)
    {
        var stream = await ConnectOwnedStreamAsync(child, current, stop);
        return stream == null ? null : new AppWindowDraftChannel(stream, stream);
    }

    internal async Task<Stream?> ConnectOwnedStreamAsync(Process child, Func<bool> current, CancellationToken stop)
    {
        if (Interlocked.Exchange(ref accepted, 1) != 0) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            // Retain the original Process handle before comparison rather than
            // looking up a possibly reused PID when a pipe client arrives.
            _ = child.SafeHandle;
            if (child.HasExited || !current() || deadline.IsCancellationRequested)
            {
                Dispose();
                return null;
            }
            await pipe.WaitForConnectionAsync(deadline.Token);
            if (GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) &&
                pid == (uint)child.Id && !child.HasExited && current() && !deadline.IsCancellationRequested)
                return pipe;
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or
            InvalidOperationException or System.ComponentModel.Win32Exception) { }
        Dispose();
        return null;
    }

    public void Dispose() => pipe.Dispose();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle handle, out uint clientProcessId);
}
#endif
