namespace MiTVCast.Tests;

internal static class DesktopEncodingTests
{
    public static void Run(Action<bool, string> check)
    {
        foreach (DesktopCodec codec in Enum.GetValues(typeof(DesktopCodec)))
        {
            string native = DesktopEncoding.Arguments(1920, 1080, 1920, 1080, 60, true, codec);
            string staged = DesktopEncoding.Arguments(1920, 1080, 1920, 1080, 60, true, codec, download: true);
            string scaled = DesktopEncoding.Arguments(2560, 1440, 1920, 1080, 60, true, codec);
            string gdi = DesktopEncoding.Arguments(2560, 1440, 1280, 720, 30, false, codec);
            string format = codec == DesktopCodec.X264 ? "yuv420p" : "nv12";
            check(native.Contains("ddagrab=output_idx=0:framerate=60:draw_mouse=1:dup_frames=1:output_fmt=bgra:video_size=1920x1080") &&
                  native.Contains("[screen] -map [screen]") && !native.Contains("gdigrab") &&
                  (codec == DesktopCodec.Nvenc ? !native.Contains("hwdownload") && !native.Contains("scale=") : native == staged),
                  $"{codec} native DXGI path matches supported surfaces");
            check(staged.Contains("hwdownload,format=bgra,scale=1920:1080:flags=fast_bilinear,format=" + format) &&
                  scaled.Contains("video_size=2560x1440,hwdownload,format=bgra,scale=1920:1080:flags=fast_bilinear,format=" + format),
                  $"{codec} cross-adapter and scaled DXGI paths");
            check(gdi.Contains("-f gdigrab -framerate 30 -draw_mouse 1 -offset_x 0 -offset_y 0 -video_size 2560x1440 -i desktop") &&
                  gdi.Contains("scale=1280:720:flags=fast_bilinear,format=" + format) &&
                  !gdi.Contains("hwdownload") && !gdi.Contains("ddagrab"), $"{codec} primary GDI capture");
            string qhd = DesktopEncoding.Arguments(3840, 2160, 2560, 1440, 30, true, codec);
            string uhd = DesktopEncoding.Arguments(3840, 2160, 3840, 2160, 30, true, codec);
            string portrait = DesktopEncoding.Arguments(2160, 3840, 2160, 3840, 30, false, codec);
            check(qhd.Contains("hwdownload,format=bgra,scale=2560:1440:") &&
                  qhd.Contains("-g 30 -maxrate 20000k -bufsize 10000k") &&
                  uhd.Contains("framerate=30:draw_mouse=1:dup_frames=1:output_fmt=bgra:video_size=3840x2160") &&
                  uhd.Contains("hwdownload") == (codec != DesktopCodec.Nvenc),
                  $"{codec} 1440p scaling and native 4K DXGI");
            check(portrait.Contains("scale=2160:3840:") &&
                  new[] { uhd, portrait }.All(s => s.Contains("-g 30 -maxrate 40000k -bufsize 20000k")) &&
                  native.Contains("-g 60 -maxrate 18000k") && gdi.Contains("-g 30 -maxrate 6000k"),
                  $"{codec} 4K rate budget works in both orientations and preserves legacy rates");
            string qhd60 = DesktopEncoding.Arguments(3840, 2160, 2560, 1440, 60, true, codec);
            string uhd60 = DesktopEncoding.Arguments(3840, 2160, 3840, 2160, 60, true, codec);
            string portrait60 = DesktopEncoding.Arguments(2160, 3840, 2160, 3840, 60, false, codec);
            check(qhd60.Contains("framerate=60") && qhd60.Contains("-maxrate 30000k") &&
                  uhd60.Contains("framerate=60") && uhd60.Contains("-maxrate 60000k") &&
                  portrait60.Contains("-framerate 60") && portrait60.Contains("-maxrate 60000k"),
                  $"{codec} requests 60 fps with 1440p and 4K rate budgets in both orientations");
            check(new[] { native, staged, scaled, gdi, qhd60, uhd60, portrait60 }.All(command =>
                command.Contains("-nostdin") && command.Contains("-xerror") &&
                command.Contains("-an -sn -dn -fps_mode passthrough") &&
                command.Contains("-profile:v high -flags:v +cgop -bf 0 -g " + (command == gdi ? "30 " : "60 ")) &&
                command.Contains("filter_units=remove_types=9,h264_metadata=aud=insert") &&
                command.EndsWith("-flush_packets 1 -f h264 pipe:1", StringComparison.Ordinal)),
                $"{codec} bounded GOP, normalized AUD and Annex B stdout");

            check(codec switch
            {
                DesktopCodec.Nvenc => native.Contains("-c:v h264_nvenc -preset p2 -tune ull -rgb_mode yuv420") &&
                    native.Contains("-rc-lookahead 0 -zerolatency 1 -delay 0"),
                DesktopCodec.Qsv => native.Contains("-c:v h264_qsv -preset veryfast -async_depth 1 -look_ahead 0") &&
                    native.Contains("-idr_interval 0") && native.Contains("-repeat_pps 0") && native.Contains("dump_extra=freq=keyframe"),
                DesktopCodec.Amf => native.Contains("-c:v h264_amf -usage ultralowlatency -quality speed") &&
                    native.Contains("-header_spacing 60") && gdi.Contains("-header_spacing 30") && native.Contains("dump_extra=freq=keyframe"),
                DesktopCodec.X264 => native.Contains("-c:v libx264 -preset ultrafast -tune zerolatency") &&
                    native.Contains("aud=1:repeat-headers=1:annexb=1"),
                _ => false
            }, $"{codec} low-latency encoder settings");
        }

        Reject(check, () => DesktopEncoding.Arguments(1920, 1080, 1920, 1080, 60, true, (DesktopCodec)123), "unknown codec");
        Reject(check, () => DesktopEncoding.Arguments(1920, 1080, 1920, 1080, 120, true, DesktopCodec.Nvenc), "invalid frame rate");
        Reject(check, () => DesktopEncoding.Arguments(1920, 1080, 1919, 1080, 30, true, DesktopCodec.Qsv), "odd output");
        Reject(check, () => DesktopEncoding.Arguments(1280, 720, 1920, 1080, 30, false, DesktopCodec.Amf), "upscaling");
        Reject(check, () => DesktopEncoding.Arguments(int.MaxValue, int.MaxValue, 1280, 720, 30, false, DesktopCodec.X264), "invalid source");
        Reject(check, () => DesktopEncoding.Arguments(3840, 2160, 3840, 2160, 120, true, DesktopCodec.Nvenc), "4K at 120 fps");
        Reject(check, () => DesktopEncoding.Arguments(5120, 1440, 5120, 1440, 60, true, DesktopCodec.Nvenc), "oversized edge at 60 fps");
        Reject(check, () => DesktopEncoding.Arguments(3000, 3000, 3000, 3000, 60, false, DesktopCodec.Amf), "oversized frame area at 60 fps");
        Reject(check, () => DesktopEncoding.Arguments(5120, 1440, 5120, 1440, 30, true, DesktopCodec.Nvenc), "oversized edge");
        Reject(check, () => DesktopEncoding.Arguments(3000, 3000, 3000, 3000, 30, false, DesktopCodec.X264), "oversized frame area");
        Reject(check, () => DesktopEncoding.Arguments(3840, 2160, 0, 0, 30, false, DesktopCodec.X264), "native refusal marker");
    }

    private static void Reject(Action<bool, string> check, Action generate, string reason)
    {
        try { generate(); }
        catch (ArgumentOutOfRangeException) { check(true, "Desktop encoding rejects " + reason); return; }
        throw new Exception("Desktop encoding accepted " + reason);
    }
}
