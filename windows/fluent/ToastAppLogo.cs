using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace Wea.App;

internal static class ToastAppLogo
{
    private const int FileLimit = 512;
    private static readonly object Gate = new();

    // Notification messages never supply image paths. Only cached PNG bytes for
    // the authenticated logical device and exact package are eligible.
    internal static Uri Resolve(AppAppearanceStore appearance, Guid device, string package)
    {
        if (appearance is null || device == Guid.Empty || string.IsNullOrWhiteSpace(package)) return null;
        try
        {
            var cached = appearance.Get(device, package);
            byte[] png = AppEntry.Map(new[] { package },
                new System.Collections.Generic.Dictionary<string, AppMetadata>(StringComparer.Ordinal)
                { [package] = cached })[0].IconPng;
            if (png is null) return null;
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WEA", "toast-icons-v1");
            string path = Path.Combine(root, Convert.ToHexString(SHA256.HashData(png)) + ".png");
            var uri = new Uri(path, UriKind.Absolute);
            if (!uri.IsFile || uri.IsUnc) return null;
            lock (Gate)
            {
                if (File.Exists(path)) return uri;
                Directory.CreateDirectory(root);
                var files = new DirectoryInfo(root).EnumerateFiles("*.png").Take(FileLimit + 1).ToArray();
                if (files.Length >= FileLimit)
                {
                    // Leave recently displayed images available to notification history.
                    var cutoff = DateTime.UtcNow.AddDays(-7);
                    var old = files.Where(f => f.LastWriteTimeUtc < cutoff)
                        .OrderBy(f => f.LastWriteTimeUtc).FirstOrDefault();
                    if (old is null) return null;
                    old.Delete();
                }
                using var source = new MemoryStream(png, writable: false);
                using var image = Image.FromStream(source, useEmbeddedColorManagement: false, validateImageData: true);
                if (image.RawFormat.Guid != ImageFormat.Png.Guid || image.Width > 256 || image.Height > 256)
                    return null;
                using var raster = new Bitmap(image, 64, 64);
                string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        raster.Save(stream, ImageFormat.Png);
                    File.Move(temporary, path);
                }
                finally { File.Delete(temporary); }
                return uri;
            }
        }
        catch (Exception)
        {
            // Decoration must not suppress a real notification.
            return null;
        }
    }
}