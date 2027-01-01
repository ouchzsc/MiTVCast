using System.IO;

namespace MiTVCast;

internal static class DesktopQuality
{
    private const int MaxEdge = 4096, MaxPixels = 4096 * 2160;
    internal static readonly (int width, int height, int fps) Automatic = (-1, -1, 60);

    // Append only. 0 x 0 requests native size. Automatic needs a separate canvas.
    private static readonly (int width, int height, int fps)[] Modes =
    {
        (1280, 720, 30), (1920, 1080, 30), (1920, 1080, 60),
        (2560, 1440, 30), (3840, 2160, 30), (0, 0, 30),
        (2560, 1440, 60), (3840, 2160, 60), (0, 0, 60), Automatic
    };

    internal static (int width, int height, int fps)? FromMode(byte mode) =>
        mode < Modes.Length ? Modes[mode] : null;

    internal static bool IsPreset(int width, int height, int fps) =>
        (width, height, fps) != Automatic && Modes.Contains((width, height, fps));

    // Native can be portrait or ultrawide. Limit both axes and the pixel count.
    internal static bool FitsFrame(int width, int height) =>
        width is >= 2 and <= MaxEdge && height is >= 2 and <= MaxEdge && width * height <= MaxPixels;

    internal static bool ValidCanvas(int width, int height) =>
        width is >= 2 and <= 8192 && height is >= 2 and <= 8192 && ((width | height) & 1) == 0;

    internal static (int width, int height) FitCanvas(int screenWidth, int screenHeight, int canvasWidth, int canvasHeight)
    {
        long pixels = (long)screenWidth * screenHeight;
        if (screenWidth < 2 || screenHeight < 2 || pixels > 33554432)
            throw new InvalidDataException("主屏幕尺寸超出支持范围。");
        if (!ValidCanvas(canvasWidth, canvasHeight))
            throw new InvalidDataException("远程桌面显示区域尺寸无效。");

        double scale = Math.Min(1, Math.Sqrt((double)MaxPixels / pixels));
        scale = Math.Min(scale, (double)Math.Min(canvasWidth, MaxEdge) / screenWidth);
        scale = Math.Min(scale, (double)Math.Min(canvasHeight, MaxEdge) / screenHeight);
        int Even(int original, bool floor)
        {
            double pairs = original * scale / 2;
            int rounded = (int)(floor ? Math.Floor(pairs) : Math.Round(pairs)) * 2;
            return Math.Max(2, Math.Min(original & ~1, rounded));
        }

        int width = Even(screenWidth, false), height = Even(screenHeight, false);
        // Nearest even rounding can put a frame just over the area limit.
        if (width * height > MaxPixels) return (Even(screenWidth, true), Even(screenHeight, true));
        return (width, height);
    }
}
