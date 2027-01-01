using System.IO;

namespace MiTVCast.Tests;

internal static class DesktopAutoSizeTests
{
    public static void Run(Action<bool, string> check)
    {
        check(DesktopQuality.Automatic == (-1, -1, 60) &&
              DesktopQuality.FromMode(9) == DesktopQuality.Automatic &&
              DesktopQuality.FromMode(10) == null && DesktopQuality.FromMode(255) == null,
              "automatic 60 fps has a distinct mode after the nine existing presets");
        check(DesktopQuality.IsPreset(0, 0, 60) && !DesktopQuality.IsPreset(-1, -1, 60) &&
              !DesktopQuality.IsPreset(3024, 1964, 60),
              "automatic sizing cannot pass through the fixed preset path");
        check(DesktopQuality.ValidCanvas(2, 8192) && DesktopQuality.ValidCanvas(8192, 2) &&
              DesktopQuality.ValidCanvas(8192, 8192), "canvas bounds are inclusive on both axes");
        foreach (var (w, h) in new[] { (0, 0), (-2, 2), (2, 1), (3, 4), (4, 3), (8194, 2), (2, 8194) })
        {
            check(!DesktopQuality.ValidCanvas(w, h), $"reject invalid canvas {w}x{h}");
            Reject(() => DesktopQuality.FitCanvas(3840, 2160, w, h));
        }
        foreach (var (w, h) in new[] { (1, 1080), (1920, 0), (-2, 4), (8192, 4097), (int.MaxValue, int.MaxValue) })
            Reject(() => DesktopQuality.FitCanvas(w, h, 1920, 1080));

        check(DesktopQuality.FitCanvas(3840, 2160, 3024, 1964) == (3024, 1700) &&
              DesktopQuality.FitCanvas(2160, 3840, 1920, 1080) == (608, 1080) &&
              DesktopQuality.FitCanvas(3440, 1440, 1920, 1080) == (1920, 804),
              "automatic sizing fits landscape, portrait and ultrawide desktops to even pixels");
        check(DesktopQuality.FitCanvas(1920, 1080, 8192, 8192) == (1920, 1080) &&
              DesktopQuality.FitCanvas(1027, 771, 1920, 1080) == (1026, 770),
              "automatic sizing never enlarges a small or odd-sized primary");
        check(DesktopQuality.FitCanvas(8192, 4096, 8192, 8192) == (4096, 2048) &&
              DesktopQuality.FitCanvas(1440, 5120, 8192, 8192) == (1152, 4096) &&
              DesktopQuality.FitCanvas(4096, 2160, 8192, 8192) == (4096, 2160),
              "automatic sizing enforces both encoded edges and accepts exact source and frame limits");
        check(DesktopQuality.FitCanvas(4000, 4000, 8192, 8192) == (2974, 2974) &&
              DesktopQuality.FitCanvas(3840, 2400, 8192, 8192) == (3762, 2350) &&
              DesktopQuality.FitCanvas(2400, 3840, 8192, 8192) == (2350, 3762),
              "automatic sizing rounds down when nearest even would exceed the pixel budget");
        check(DesktopQuality.FitCanvas(3840, 2160, 2, 2) == (2, 2) &&
              DesktopQuality.FitCanvas(2, 16777216, 8192, 8192) == (2, 4096) &&
              DesktopQuality.FitCanvas(16777216, 2, 2, 8192) == (2, 2),
              "extreme aspect ratios retain at least two pixels on each axis");
    }

    private static void Reject(Action fit)
    {
        try { fit(); }
        catch (InvalidDataException) { return; }
        throw new Exception("Automatic sizing accepted invalid dimensions");
    }
}
