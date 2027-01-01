namespace MiTVCast;

internal static class DesktopQuality
{
    // MCD1 signs the single-digit index, never a peer-supplied pixel size.
    // Append only. A 0 x 0 bounding box requests the primary screen's own size.
    private static readonly (int width, int height, int fps)[] Modes =
    {
        (1280, 720, 30), (1920, 1080, 30), (1920, 1080, 60),
        (2560, 1440, 30), (3840, 2160, 30), (0, 0, 30),
        (2560, 1440, 60), (3840, 2160, 60), (0, 0, 60)
    };

    internal static (int width, int height, int fps)? FromMode(byte mode) =>
        mode < Modes.Length ? Modes[mode] : null;

    internal static bool IsPreset(int width, int height, int fps) =>
        Modes.Contains((width, height, fps));

    // Native can be portrait or ultrawide. Limit both axes and the pixel count.
    internal static bool FitsFrame(int width, int height) =>
        width is >= 2 and <= 4096 && height is >= 2 and <= 4096 && width * height <= 4096 * 2160;
}
