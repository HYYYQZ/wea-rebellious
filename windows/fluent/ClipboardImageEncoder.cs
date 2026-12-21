using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Wea.App;

internal sealed class ClipboardImageLimitException : InvalidOperationException { }

internal static class ClipboardImageEncoder
{
    internal const int Limit = 16 * 1024 * 1024;
    private const uint CfDib = 8;

    public static bool HasImage() => System.Windows.Clipboard.ContainsData("PNG") || System.Windows.Clipboard.ContainsImage();

    public static byte[] ReadCurrent(uint sequence)
    {
        var data = System.Windows.Clipboard.GetDataObject();
        if (data != null && data.GetDataPresent("PNG", false))
        {
            var raw = data.GetData("PNG", false);
            if (raw is byte[] bytes) return ValidateForSequence(bytes, sequence);
            if (raw is Stream stream)
            {
                using var bounded = new MemoryStream();
                var block = new byte[8192];
                if (stream.CanSeek) stream.Position = 0;
                int count;
                while ((count = stream.Read(block, 0, block.Length)) > 0)
                {
                    if (bounded.Length + count > Limit) throw new ClipboardImageLimitException();
                    bounded.Write(block, 0, count);
                }
                return ValidateForSequence(bounded.ToArray(), sequence);
            }
            throw new InvalidOperationException("Unsupported native clipboard PNG.");
        }

        bool explicitAlphaFormat = data != null && (data.GetDataPresent("Format17", false) || data.GetDataPresent("DeviceIndependentBitmapV5", false));
        var image = System.Windows.Clipboard.GetImage() ?? throw new InvalidOperationException("No clipboard bitmap.");
        if (Sequence() != sequence) throw new InvalidOperationException("Clipboard changed.");
        var header = ReadDibHeader(sequence);
        var result = EncodeBitmap(image, header, explicitAlphaFormat);
        if (Sequence() != sequence) throw new InvalidOperationException("Clipboard changed.");
        return result;
    }

    private static byte[] ValidateForSequence(byte[] bytes, uint sequence)
    {
        var result = ValidatePng(bytes);
        if (Sequence() != sequence) throw new InvalidOperationException("Clipboard changed.");
        return result;
    }

    internal static byte[] ValidatePng(byte[] bytes)
    {
        if (bytes.Length > Limit) throw new ClipboardImageLimitException();
        if (bytes.Length < 24 ||
            !bytes.AsSpan(0, 8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}) ||
            !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8))
            throw new InvalidOperationException("Invalid clipboard PNG.");
        var width = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16,4));
        var height = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20,4));
        CheckDimensions(width, height);
        using var input = new MemoryStream(bytes, false);
        var frame = new PngBitmapDecoder(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        if ((uint)frame.PixelWidth != width || (uint)frame.PixelHeight != height) throw new InvalidOperationException("Clipboard PNG dimensions changed.");
        return bytes;
    }

    internal static bool IsOpaqueLegacyDib32(byte[] header, int width, int height)
    {
        if (header == null || header.Length != 40) return false;
        var h = header.AsSpan();
        return BinaryPrimitives.ReadUInt32LittleEndian(h) == 40 &&
            BinaryPrimitives.ReadInt32LittleEndian(h.Slice(4)) == width &&
            Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(h.Slice(8))) == height &&
            BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(12)) == 1 &&
            BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(14)) == 32 &&
            BinaryPrimitives.ReadUInt32LittleEndian(h.Slice(16)) == 0;
    }

    internal static bool IsOpaqueRgb24(byte[] header, int width, int height)
    {
        if (header == null || header.Length != 40) return false;
        var h = header.AsSpan();
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(h);
        return (size == 40 || size == 108 || size == 124) &&
            BinaryPrimitives.ReadInt32LittleEndian(h.Slice(4)) == width &&
            Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(h.Slice(8))) == height &&
            BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(12)) == 1 &&
            BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(14)) == 24 &&
            BinaryPrimitives.ReadUInt32LittleEndian(h.Slice(16)) == 0;
    }

    internal static byte[] EncodeBitmap(BitmapSource image, byte[] header, bool explicitAlphaFormat = false)
    {
        CheckDimensions((uint)image.PixelWidth, (uint)image.PixelHeight);
        if (image.Format == PixelFormats.Bgra32 && (IsOpaqueRgb24(header, image.PixelWidth, image.PixelHeight) || (!explicitAlphaFormat && IsOpaqueLegacyDib32(header, image.PixelWidth, image.PixelHeight))))
        {
            int stride = image.PixelWidth * 4;
            byte[] pixels = new byte[stride * image.PixelHeight];
            image.CopyPixels(pixels, stride, 0);
            bool allAlphaZero = true;
            for (int i = 3; i < pixels.Length; i += 4)
                if (pixels[i] != 0) { allAlphaZero = false; break; }
            if (allAlphaZero)
                image = BitmapSource.Create(image.PixelWidth, image.PixelHeight, image.DpiX, image.DpiY, PixelFormats.Bgr32, null, pixels, stride);
        }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var output = new MemoryStream();
        encoder.Save(output);
        if (output.Length > Limit) throw new ClipboardImageLimitException();
        return output.ToArray();
    }

    private static void CheckDimensions(uint width, uint height)
    {
        if (width == 0 || height == 0 || width > 4096 || height > 4096 || (ulong)width * height > 16000000)
            throw new ClipboardImageLimitException();
    }

    private static byte[] ReadDibHeader(uint sequence)
    {
        if (sequence == 0 || Sequence() != sequence || !OpenClipboard(IntPtr.Zero)) return null;
        try
        {
            if (Sequence() != sequence || !IsClipboardFormatAvailable(CfDib)) return null;
            var handle = GetClipboardData(CfDib);
            if (handle == IntPtr.Zero || GlobalSize(handle).ToUInt64() < 40) return null;
            var ptr = GlobalLock(handle);
            if (ptr == IntPtr.Zero) return null;
            try { var header = new byte[40]; Marshal.Copy(ptr, header, 0, header.Length); return header; }
            finally { GlobalUnlock(handle); }
        }
        finally { CloseClipboard(); }
    }

    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr window);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll", EntryPoint="GetClipboardSequenceNumber")] private static extern uint Sequence();
    [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr handle);
}
