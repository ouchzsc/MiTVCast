using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MiTVCast;

internal static class ThumbnailImage
{
    internal const int MaxCoverBytes = 8 * 1024 * 1024;
    internal const int MaxJpegBytes = 24 * 1024;

    public static byte[]? Cover(Stream stream, bool png, CancellationToken token)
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
            return Encode(decoder.Frames[0], token);
        }
        catch (Exception) when (!token.IsCancellationRequested) { return null; }
    }

    public static byte[]? Video(string path, Stream video, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var cached = CachedThumbnail(path, token);
            if (cached != null) return cached;
        }
        catch (Exception) when (!token.IsCancellationRequested) { }
        token.ThrowIfCancellationRequested();
        if (!MediaTools.Available) return null;
        using var frame = MediaTools.Thumbnail(video, Path.GetExtension(path), token);
        return frame == null ? null : Cover(frame, false, token);
    }

    private static byte[]? Encode(BitmapSource image, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int w = image.PixelWidth, h = image.PixelHeight;
        if (w is <= 0 or > 16384 || h is <= 0 or > 16384 || (long)w * h > 16 * 1024 * 1024) return null;
        foreach (int width in new[] { 384, 192 })
        {
            double scale = Math.Min(1, Math.Min((double)width / w, width * 9.0 / 16 / h));
            var scaled = scale < 1 ? new TransformedBitmap(image, new ScaleTransform(scale, scale)) : image;
            var rgb = new FormatConvertedBitmap(scaled, PixelFormats.Bgr24, null, 0);
            if (rgb.PixelWidth > 400 || rgb.PixelHeight > 240) return null;
            int stride = rgb.PixelWidth * 3;
            byte[] pixels = new byte[stride * rgb.PixelHeight];
            rgb.CopyPixels(pixels, stride, 0);
            // Use a new pixel-only source. No original metadata, EXIF or embedded thumbnail is copied.
            var clean = BitmapSource.Create(rgb.PixelWidth, rgb.PixelHeight, 96, 96, PixelFormats.Bgr24, null, pixels, stride);
            foreach (int quality in new[] { 78, 52 })
            {
                token.ThrowIfCancellationRequested();
                var encoder = new JpegBitmapEncoder { QualityLevel = quality };
                encoder.Frames.Add(BitmapFrame.Create(clean));
                using var output = new MemoryStream();
                encoder.Save(output);
                if (output.Length is > 0 and <= MaxJpegBytes) return output.ToArray();
            }
        }
        return null;
    }

    private static byte[]? CachedThumbnail(string path, CancellationToken token)
    {
        // Never invoke a third-party Shell thumbnail extractor or use the generic file icon.
        const uint thumbnailOnly = 0x8, inCacheOnly = 0x10;
        Guid iid = typeof(IShellItemImageFactory).GUID;
        if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory) < 0 || factory == null)
            return null;
        IntPtr bitmap = IntPtr.Zero;
        try
        {
            if (factory.GetImage(new SizeRequest { Width = 384, Height = 216 }, thumbnailOnly | inCacheOnly,
                out bitmap) < 0 || bitmap == IntPtr.Zero) return null;
            var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            return Encode(source, token);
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
