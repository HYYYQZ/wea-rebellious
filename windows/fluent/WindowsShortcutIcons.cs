using System;
using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Wea.App;

internal static class WindowsShortcutIcons
{
    internal static string GetOrCreate(WindowsShortcutRequest request,byte[] png,string cacheRoot=null)
    {
        // Bound decoded dimensions before calling the platform decoder.
        if(request==null || request.DeviceId==Guid.Empty || !DeviceCardPins.IsPackage(request.Package) ||
            png is not { Length: >= 33 and <= 262144 } ||
            !png.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}) ||
            !png.AsSpan(12,4).SequenceEqual("IHDR"u8))return null;
        uint width=BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16,4));
        uint height=BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20,4));
        if(width<1 || width>512 || height<1 || height>512)return null;

        try
        {
            string root=cacheRoot??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WEA","shortcut-icons-v1");
            string folder=Path.Combine(root,request.DeviceId.ToString("N"));
            string appKey=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Package)).AsSpan(0,8));
            string version=Convert.ToHexString(SHA256.HashData(png).AsSpan(0,16));
            string path=Path.Combine(folder,appKey+"-"+version+".ico");
            if(File.Exists(path))return path;

            using var input=new MemoryStream(png,writable:false);
            using var source=Image.FromStream(input,useEmbeddedColorManagement:false,validateImageData:true);
            if(source.Width!=width||source.Height!=height)return null;
            int max=Math.Min(96,Math.Max(source.Width,source.Height));
            var sizes=new[]{16,24,32,48,64,96}.Where(s=>s<=max).Append(max).Distinct().Order().ToArray();
            var images=sizes.Select(size=>Render(source,size)).ToArray();
            Directory.CreateDirectory(folder);
            string temp=Path.Combine(folder,"."+Guid.NewGuid().ToString("N")+".tmp");
            try
            {
                using(var file=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                using(var writer=new BinaryWriter(file))
                {
                    writer.Write((ushort)0);writer.Write((ushort)1);writer.Write((ushort)sizes.Length);
                    int offset=6+16*sizes.Length;
                    for(int i=0;i<sizes.Length;i++)
                    {
                        writer.Write((byte)sizes[i]);writer.Write((byte)sizes[i]);
                        writer.Write((byte)0);writer.Write((byte)0);
                        writer.Write((ushort)1);writer.Write((ushort)32);
                        writer.Write(images[i].Length);writer.Write(offset);
                        offset+=images[i].Length;
                    }
                    foreach(byte[] image in images)writer.Write(image);
                }
                try{File.Move(temp,path,overwrite:false);}
                catch(IOException) when(File.Exists(path)){}
                return path;
            }
            finally { if(File.Exists(temp))File.Delete(temp); }
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException or
            System.Runtime.InteropServices.ExternalException or OutOfMemoryException)
        { return null; }
    }

    private static byte[] Render(Image source,int size)
    {
        using var bitmap=new Bitmap(size,size,PixelFormat.Format32bppArgb);
        using(var g=Graphics.FromImage(bitmap))
        {
            g.Clear(Color.Transparent);
            g.CompositingMode=CompositingMode.SourceCopy;
            g.InterpolationMode=InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode=PixelOffsetMode.HighQuality;
            double scale=(double)size/Math.Max(source.Width,source.Height);
            float w=(float)(source.Width*scale),h=(float)(source.Height*scale);
            g.DrawImage(source,new RectangleF((size-w)/2,(size-h)/2,w,h));
        }
        using var output=new MemoryStream();
        bitmap.Save(output,ImageFormat.Png);
        return output.ToArray();
    }
}
