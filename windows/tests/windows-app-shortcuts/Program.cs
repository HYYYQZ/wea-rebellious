using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Wea.App;

internal static class Program
{
    static int passes;
    static void Check(bool result,string name)
    {
        if(!result)throw new InvalidOperationException(name);
        passes++;
        Console.WriteLine("PASS "+name);
    }
    [STAThread]
    static void Main()
    {
        var original=new WindowsShortcutRequest(Guid.NewGuid(),"org.example.app");
        Check(WindowsShortcutRequest.Parse(original.Arguments.Split(' '))==original,"round-trip stores exact profile and package");
        Check(WindowsShortcutRequest.Parse(new[]{WindowsShortcutRequest.Switch,Guid.Empty.ToString("D"),"org.example.safe"})==null,
            "empty profiles never activate");
        Check(WindowsShortcutRequest.Parse(new[]{WindowsShortcutRequest.Switch,original.DeviceId.ToString("D"),"org.example;id"})==null &&
            WindowsShortcutRequest.Parse(new[]{WindowsShortcutRequest.Switch,original.DeviceId.ToString("D"),"org.example.safe","--force"})==null,
            "invalid package or extra switches never activate");
        Check(WindowsShortcutRequest.FileStem("CON.txt",original.Package).StartsWith("_",StringComparison.Ordinal) &&
            !WindowsShortcutRequest.FileStem(@"A\B:/C*",original.Package).Any(c=>Path.GetInvalidFileNameChars().Contains(c)),
            "reserved Windows name and path separators are sanitized");
        Check(WindowsShortcutRequest.FileStem(" .. ",original.Package)==original.Package+" - WEA","no display label falls back to the package");
        using var stream=new MemoryStream();
        WindowsShortcutPipe.WriteAsync(stream,original,CancellationToken.None).GetAwaiter().GetResult();
        stream.Position=0;
        Check(WindowsShortcutPipe.ReadAsync(stream,CancellationToken.None).GetAwaiter().GetResult()==original,"bounded activation packet round-trips");
        using var invalid=new MemoryStream(new byte[]{0xff,0xff,0xff,0x0f});
        Check(WindowsShortcutPipe.ReadAsync(invalid,CancellationToken.None).GetAwaiter().GetResult()==null,"oversized activation packets are rejected");
        TestPipe(original).GetAwaiter().GetResult();
        TestLink(original);
        TestCachedIcon(original);
        Console.WriteLine($"Windows shortcut checks passed: {passes}");
    }
    static void TestCachedIcon(WindowsShortcutRequest request)
    {
        string root=Path.Combine(AppContext.BaseDirectory,"fixture-icons-"+Guid.NewGuid().ToString("N"));
        string icon=null,other=null;
        using var bitmap=new System.Drawing.Bitmap(48,40);
        bitmap.SetPixel(20,20,System.Drawing.Color.Orange);
        using var png=new MemoryStream();
        bitmap.Save(png,System.Drawing.Imaging.ImageFormat.Png);
        var bytes=png.ToArray();
        try
        {
            icon=WindowsShortcutIcons.GetOrCreate(request,bytes,root);
            Check(icon!=null && File.Exists(icon) && WindowsShortcutIcons.GetOrCreate(request,bytes,root)==icon,
                "cached app PNG becomes a stable, reusable Windows icon");
            using(var native=new System.Drawing.Icon(icon,48,48))
                Check(native.Width==48&&native.Height==48,"Windows accepts the ICO and presents the source-resolution icon");
            TestLink(request,icon);
            other=WindowsShortcutIcons.GetOrCreate(request with { DeviceId=Guid.NewGuid() },bytes,root);
            Check(other!=null && other != icon,"same app package on different paired devices uses separate caches");
            var malformed=(byte[])bytes.Clone();malformed[16]=1;
            Check(WindowsShortcutIcons.GetOrCreate(request,null,root)==null &&
                WindowsShortcutIcons.GetOrCreate(request,malformed,root)==null,"unavailable or oversized cache metadata falls back safely");
        }
        finally
        {
            foreach(string file in new[]{icon,other})if(file!=null){File.Delete(file);Directory.Delete(Path.GetDirectoryName(file));}
            if(Directory.Exists(root))Directory.Delete(root);
        }
    }
    static async Task TestPipe(WindowsShortcutRequest original)
    {
        string pipe="WEA-Shortcut-fixture-"+Guid.NewGuid().ToString("N");
        using var stop=new CancellationTokenSource();
        var accepted=new TaskCompletionSource<WindowsShortcutRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener=WindowsShortcutPipe.ListenAsync(r=>accepted.TrySetResult(r),stop.Token,pipe);
        try
        {
            Check(await WindowsShortcutPipe.TryForwardAsync(original,pipe) &&
                await accepted.Task.WaitAsync(TimeSpan.FromSeconds(3))==original,"existing-instance pipe delivers the exact request");
        }
        finally { stop.Cancel();await listener.WaitAsync(TimeSpan.FromSeconds(4)); }
    }
    static void TestLink(WindowsShortcutRequest original,string icon=null)
    {
        var root=Path.Combine(AppContext.BaseDirectory,"fixture-link-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string fake=Path.Combine(AppContext.BaseDirectory,"WEA.exe");
        if(File.Exists(fake))throw new InvalidOperationException("Fixture executable path already exists.");
        using(var f=new FileStream(fake,FileMode.CreateNew,FileAccess.Write,FileShare.None)) { }
        string first=null,second=null;
        object shell=null,link=null;
        try
        {
            first=WindowsToastAppRegistration.SavePlainAppShortcut(root,"样例应用",original,icon);
            var snapshot=File.ReadAllBytes(first);
            second=WindowsToastAppRegistration.SavePlainAppShortcut(root,"样例应用",original,icon);
            Check(first!=second && snapshot.SequenceEqual(File.ReadAllBytes(first)) && File.Exists(second),"same-name exports never overwrite");
            shell=Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell",throwOnError:true)!);
            link=((dynamic)shell).CreateShortcut(first);
            string arguments=((dynamic)link).Arguments;
            string target=((dynamic)link).TargetPath;
            string iconLocation=((dynamic)link).IconLocation;
            Check(iconLocation.StartsWith(icon??fake,StringComparison.OrdinalIgnoreCase),"native shortcut points to the expected cached or fallback icon");
            Check(StringComparer.OrdinalIgnoreCase.Equals(target,fake)&&WindowsShortcutRequest.Parse(arguments.Split(' '))==original,
                "native .lnk opens WEA with the same application identity, no credentials");
        }
        finally
        {
            if(link!=null&&Marshal.IsComObject(link))Marshal.FinalReleaseComObject(link);
            if(shell!=null&&Marshal.IsComObject(shell))Marshal.FinalReleaseComObject(shell);
            if(first!=null)File.Delete(first);
            if(second!=null)File.Delete(second);
            File.Delete(fake);
            Directory.Delete(root);
        }
    }
}
