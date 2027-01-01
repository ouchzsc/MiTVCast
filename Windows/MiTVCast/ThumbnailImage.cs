using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MiTVCast;

// The two TV profiles share the original socket payload limit.
internal enum ThumbnailProfile { Legacy, TV, Desktop }

internal static class ThumbnailImage
{
    internal const int MaxCoverBytes = 8 * 1024 * 1024;
    internal const int MaxJpegBytes = 24 * 1024;
    internal const int MaxDesktopJpegBytes = 64 * 1024;

    internal static int Width(ThumbnailProfile profile) =>
        profile is ThumbnailProfile.Desktop or ThumbnailProfile.TV ? 768 : 384;

    public static byte[]? Cover(Stream stream, bool png, CancellationToken token,
        ThumbnailProfile profile = ThumbnailProfile.Legacy)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (stream.Length is <= 0 or > MaxCoverBytes) return null;
            // Force an in-process raster decoder and ignore embedded color profiles.
            // Delay pixel decoding until we have checked the frame dimensions.
            const BitmapCreateOptions options = BitmapCreateOptions.IgnoreColorProfile;
            BitmapDecoder decoder = png
                ? new PngBitmapDecoder(stream, options, BitmapCacheOption.None)
                : new JpegBitmapDecoder(stream, options, BitmapCacheOption.None);
            return Encode(decoder.Frames[0], token, profile);
        }
        catch (Exception) when (!token.IsCancellationRequested) { return null; }
    }

    public static byte[]? Video(string path, Stream video, CancellationToken token,
        ThumbnailProfile profile = ThumbnailProfile.Legacy)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var cached = CachedThumbnail(path, token, profile);
            if (cached != null) return cached;
        }
        catch (Exception) when (!token.IsCancellationRequested) { }
        token.ThrowIfCancellationRequested();
        if (!MediaTools.Available) return null;
        using var frame = MediaTools.Thumbnail(video, Path.GetExtension(path), token, profile);
        return frame == null ? null : Cover(frame, false, token, profile);
    }

    private static byte[]? Encode(BitmapSource image, CancellationToken token, ThumbnailProfile profile)
    {
        token.ThrowIfCancellationRequested();
        int w = image.PixelWidth, h = image.PixelHeight;
        if (w is <= 0 or > 16384 || h is <= 0 or > 16384 || (long)w * h > 16 * 1024 * 1024) return null;
        int limit = profile == ThumbnailProfile.Desktop ? MaxDesktopJpegBytes : MaxJpegBytes;
        // Retry from the original pixels, never by scaling up or re-encoding a previous JPEG.
        for (int width = Width(profile); width >= 192; width /= 2)
        {
            token.ThrowIfCancellationRequested();
            int height = width * 9 / 16;
            double scale = Math.Min(1, Math.Min((double)width / w, (double)height / h));
            var scaled = scale < 1 ? new TransformedBitmap(image, new ScaleTransform(scale, scale)) : image;
            var rgb = new FormatConvertedBitmap(scaled, PixelFormats.Bgr24, null, 0);
            if (rgb.PixelWidth > width || rgb.PixelHeight > height) continue;
            int stride = rgb.PixelWidth * 3;
            byte[] pixels = new byte[stride * rgb.PixelHeight];
            rgb.CopyPixels(pixels, stride, 0);
            // Use a new pixel-only source. No original metadata, EXIF or embedded thumbnail is copied.
            var clean = BitmapSource.Create(rgb.PixelWidth, rgb.PixelHeight, 96, 96, PixelFormats.Bgr24, null, pixels, stride);
            foreach (int quality in width == 768 ? new[] { 86, 72, 58, 46 } : new[] { 78, 52 })
            {
                token.ThrowIfCancellationRequested();
                var encoder = new JpegBitmapEncoder { QualityLevel = quality };
                encoder.Frames.Add(BitmapFrame.Create(clean));
                using var output = new MemoryStream();
                encoder.Save(output);
                if (output.Length > 0 && output.Length <= limit) return output.ToArray();
            }
        }
        return null;
    }

    private static byte[]? CachedThumbnail(string path, CancellationToken token, ThumbnailProfile profile)
    {
        // Never invoke a third-party Shell thumbnail extractor or use the generic file icon.
        const uint thumbnailOnly = 0x8, inCacheOnly = 0x10;
        Guid iid = typeof(IShellItemImageFactory).GUID;
        if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory) < 0 || factory == null)
            return null;
        IntPtr bitmap = IntPtr.Zero;
        try
        {
            int width = Width(profile);
            if (factory.GetImage(new SizeRequest { Width = width, Height = width * 9 / 16 }, thumbnailOnly | inCacheOnly,
                out bitmap) < 0 || bitmap == IntPtr.Zero) return null;
            var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            return Encode(source, token, profile);
        }
        finally
        {
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            Marshal.ReleaseComObject(factory);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SizeRequest { internal int Width, Height; }

    [ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SizeRequest size, uint flags, out IntPtr bitmap);
    }

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? factory);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr bitmap);
}
