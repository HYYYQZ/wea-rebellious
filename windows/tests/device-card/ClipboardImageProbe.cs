using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

static class ClipboardImageProbe
{
    public static int Run()
    {
        Check(PixelFormats.Bgr32, new byte[] { 0, 0, 255, 0, 0, 255, 0, 0 }, new byte[] { 0, 0, 255, 255, 0, 255, 0, 255 });
        Check(PixelFormats.Bgra32, new byte[] { 20, 80, 200, 128, 200, 90, 10, 255 }, new byte[] { 20, 80, 200, 128, 200, 90, 10, 255 });
        Check(PixelFormats.Pbgra32, new byte[] { 0, 64, 0, 128, 255, 0, 0, 255 }, new byte[] { 0, 127, 0, 128, 255, 0, 0, 255 });
        Check(PixelFormats.Bgra32, new byte[] { 0, 0, 0, 255, 0, 0, 0, 255 }, new byte[] { 0, 0, 0, 255, 0, 0, 0, 255 });
        Console.WriteLine("PASS: 4 in-memory WPF DataObject PNG pixel and alpha probes");
        var dib = new byte[40];
        dib[0] = 40; dib[4] = 2; dib[8] = 1; dib[12] = 1; dib[14] = 32;
        CheckProduct(new byte[] {0,0,255,0,0,255,0,0}, dib, new byte[] {0,0,255,255,0,255,0,255});
        CheckProduct(new byte[8], dib, new byte[] {0,0,0,255,0,0,0,255});
        CheckProduct(new byte[] {20,80,200,128,200,90,10,255}, dib, new byte[] {20,80,200,128,200,90,10,255});
        var bitfields = (byte[])dib.Clone(); bitfields[16] = 3;
        if (Wea.App.ClipboardImageEncoder.IsOpaqueLegacyDib32(bitfields,2,1)) throw new InvalidOperationException("Bitfields alpha must not be inferred");
        if (Wea.App.ClipboardImageEncoder.IsOpaqueLegacyDib32(dib,3,1)) throw new InvalidOperationException("Dimensions must match");
        var untouched = CheckProduct(new byte[8], null, new byte[8]);
        if (!ReferenceEquals(untouched, Wea.App.ClipboardImageEncoder.ValidatePng(untouched))) throw new InvalidOperationException("Native PNG must pass through unchanged");
        Console.WriteLine("PASS: production encoder legacy DIB / transparency / native PNG checks");
        var dib24 = (byte[])dib.Clone(); dib24[14] = 24;
        CheckProduct(new byte[] {0,0,255,0,0,255,0,0}, dib24, new byte[] {0,0,255,255,0,255,0,255}, true);
        var dibV5_24 = (byte[])dib24.Clone(); dibV5_24[0] = 124;
        CheckProduct(new byte[] {0,0,255,0,0,255,0,0}, dibV5_24, new byte[] {0,0,255,255,0,255,0,255}, true);
        CheckProduct(new byte[8], dib, new byte[8], true);
        Console.WriteLine("PASS: measured 24-bit DIB case with V5 present; real 32-bit transparent path unchanged");
        var uhd = BitmapSource.Create(3840,2160,96,96,PixelFormats.Bgr32,null,new byte[3840*2160*4],3840*4);
        var uhdBytes = Wea.App.ClipboardImageEncoder.EncodeBitmap(uhd,null);
        Wea.App.ClipboardImageEncoder.ValidatePng(uhdBytes);
        var noisy = new byte[1920*1080*4]; new Random(12345).NextBytes(noisy);
        var noisyBytes = Wea.App.ClipboardImageEncoder.EncodeBitmap(BitmapSource.Create(1920,1080,96,96,PixelFormats.Bgr32,null,noisy,1920*4),null);
        if (noisyBytes.Length <= 1024*1024 || noisyBytes.Length > Wea.App.ClipboardImageEncoder.Limit) throw new InvalidOperationException("Expected PNG above old size ceiling");
        Wea.App.ClipboardImageEncoder.ValidatePng(noisyBytes);
        bool overBytes = false, overPixels = false;
        try { Wea.App.ClipboardImageEncoder.ValidatePng(new byte[16*1024*1024+1]); } catch (Wea.App.ClipboardImageLimitException) { overBytes = true; }
        var header = (byte[])untouched.Clone();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(16,4),4096);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(20,4),4096);
        try { Wea.App.ClipboardImageEncoder.ValidatePng(header); } catch (Wea.App.ClipboardImageLimitException) { overPixels = true; }
        if (!overBytes || !overPixels) throw new InvalidOperationException("Expected typed limit failures");
        Console.WriteLine("PASS: UHD and >1 MiB PNG, typed byte and pixel limit rejections");
        return 0;
    }

    private static byte[] CheckProduct(byte[] input, byte[] dib, byte[] expected, bool explicitAlphaFormat = false)
    {
        var image = BitmapSource.Create(2,1,96,96,PixelFormats.Bgra32,null,input,8);
        var bytes = Wea.App.ClipboardImageEncoder.EncodeBitmap(image,dib,explicitAlphaFormat);
        using var stream = new MemoryStream(bytes);
        var decoded = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        var converted = new FormatConvertedBitmap(decoded, PixelFormats.Bgra32, null, 0);
        var actual = new byte[8]; converted.CopyPixels(actual,8,0);
        if (!actual.SequenceEqual(expected)) throw new InvalidOperationException($"Product bytes: {Convert.ToHexString(actual)} expected {Convert.ToHexString(expected)}");
        return bytes;
    }

    private static void Check(PixelFormat format, byte[] input, byte[] expected)
    {
        var bitmap = BitmapSource.Create(2, 1, 96, 96, format, null, input, 8);
        var data = new DataObject();
        data.SetData(DataFormats.Bitmap, bitmap);
        var image = data.GetData(DataFormats.Bitmap, true) as BitmapSource ?? throw new InvalidOperationException("Missing synthetic bitmap");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        stream.Position = 0;
        var decoded = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        var converted = new FormatConvertedBitmap(decoded, PixelFormats.Bgra32, null, 0);
        var actual = new byte[8];
        converted.CopyPixels(actual, 8, 0);
        if (!actual.SequenceEqual(expected)) throw new InvalidOperationException($"{format} PNG pixels differ: {Convert.ToHexString(actual)} expected {Convert.ToHexString(expected)}");
    }
}
