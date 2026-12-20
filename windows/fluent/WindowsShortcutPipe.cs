using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Wea.App;

internal sealed record WindowsShortcutRequest(Guid DeviceId, string Package)
{
    internal const string Switch = "--wea-app-shortcut";
    internal static WindowsShortcutRequest Parse(string[] args) =>
        args is { Length: 3 } && args[0] == Switch && Guid.TryParseExact(args[1],"D",out var deviceId) &&
        deviceId != Guid.Empty && DeviceCardPins.IsPackage(args[2]) ? new(deviceId,args[2]) : null;
    internal string Arguments => Switch + " " + DeviceId.ToString("D") + " " + Package;

    internal static string FileStem(string label, string package)
    {
        var invalid=Path.GetInvalidFileNameChars();
        var result=new StringBuilder();
        foreach(var c in (label??"").Normalize())
        {
            if(result.Length>=64)break;
            result.Append(Array.IndexOf(invalid,c)>=0||Char.IsControl(c)||
                Char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format ? '_' : c);
        }
        if(result.Length>0&&Char.IsHighSurrogate(result[^1]))result.Length--;
        var clean=result.ToString().Trim().TrimEnd('.',' ');
        if (clean.Length==0)clean=package;
        string leading=clean.Split('.')[0].TrimEnd(' ');
        if (System.Text.RegularExpressions.Regex.IsMatch(leading,@"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$",System.Text.RegularExpressions.RegexOptions.IgnoreCase|System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            clean="_"+clean;
        return clean + " - WEA";
    }
}

internal static class WindowsShortcutPipe
{
    private static readonly UTF8Encoding WireEncoding = new(false,true);
    private static string Name()
    {
        using var identity=WindowsIdentity.GetCurrent();
        string sid=identity.User?.Value ?? throw new InvalidOperationException("Current Windows user is not available.");
        var hash=SHA256.HashData(Encoding.UTF8.GetBytes(sid + "/" + System.Diagnostics.Process.GetCurrentProcess().SessionId));
        return "WEA-AppShortcut-v1-" + Convert.ToHexString(hash.AsSpan(0,16));
    }

    internal static async Task<bool> TryForwardAsync(WindowsShortcutRequest request,string pipeName=null)
    {
        bool connected=false;
        try
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var client=new NamedPipeClientStream(".",pipeName??Name(),PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(450,timeout.Token).ConfigureAwait(false);
            connected=true;
            // Once the existing instance receives anything, never start a second
            // broker or send the launch again if its acknowledgement is lost.
            await WriteAsync(client,request,timeout.Token).ConfigureAwait(false);
            var ack=new byte[1];
            await client.ReadExactlyAsync(ack,timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or OperationCanceledException or TimeoutException)
        { return connected; }
    }

    internal static async Task ListenAsync(Action<WindowsShortcutRequest> dispatch,CancellationToken stop,string pipeName=null)
    {
        try
        {
            using var server=new NamedPipeServerStream(pipeName??Name(),PipeDirection.InOut,1,PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            while(!stop.IsCancellationRequested)
            {
                await server.WaitForConnectionAsync(stop).ConfigureAwait(false);
                try
                {
                    using var time=CancellationTokenSource.CreateLinkedTokenSource(stop);
                    time.CancelAfter(TimeSpan.FromSeconds(2));
                    var request=await ReadAsync(server,time.Token).ConfigureAwait(false);
                    if(request!=null)dispatch(request);
                    await server.WriteAsync(new byte[]{request!=null?(byte)1:(byte)0},time.Token).ConfigureAwait(false);
                }
                catch(Exception e) when(e is IOException or OperationCanceledException or DecoderFallbackException) { }
                finally { if(server.IsConnected)server.Disconnect(); }
            }
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or OperationCanceledException)
        { System.Diagnostics.Debug.WriteLine("Windows shortcut listener stopped: "+e.GetType().Name); }
    }

    internal static async Task WriteAsync(Stream stream,WindowsShortcutRequest request,CancellationToken token)
    {
        var data=WireEncoding.GetBytes(request.Arguments);
        var size=new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(size,data.Length);
        await stream.WriteAsync(size,token).ConfigureAwait(false);
        await stream.WriteAsync(data,token).ConfigureAwait(false);
    }

    internal static async Task<WindowsShortcutRequest> ReadAsync(Stream stream,CancellationToken token)
    {
        var size=new byte[4];
        await stream.ReadExactlyAsync(size,token).ConfigureAwait(false);
        int count=BinaryPrimitives.ReadInt32LittleEndian(size);
        if(count<1||count>512)return null;
        var data=new byte[count];
        await stream.ReadExactlyAsync(data,token).ConfigureAwait(false);
        return WindowsShortcutRequest.Parse(WireEncoding.GetString(data).Split(' '));
    }
}
