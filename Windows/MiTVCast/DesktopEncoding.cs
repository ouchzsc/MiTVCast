using System.Globalization;

namespace MiTVCast;

internal enum DesktopCodec { Nvenc, Qsv, Amf, X264 }

internal static class DesktopEncoding
{
    // The caller verifies that DXGI output 0 is the primary display. All
    // sources, filters and sinks are fixed here, independent of peer input.
    internal static string Arguments(int screenWidth, int screenHeight, int width, int height,
        int fps, bool dxgi, DesktopCodec codec, bool download = false)
    {
        if (screenWidth < 2 || screenHeight < 2 || (long)screenWidth * screenHeight > 33554432)
            throw new ArgumentOutOfRangeException(nameof(screenWidth));
        if (width < 2 || width > screenWidth || (width & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(width));
        if (height < 2 || height > screenHeight || (height & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(height));
        if (!DesktopQuality.FitsFrame(width, height)) throw new ArgumentOutOfRangeException(nameof(width));
        if (fps is not (30 or 60))
            throw new ArgumentOutOfRangeException(nameof(fps));

        // FFmpeg 7.1 ddagrab produces D3D11 with BGRA surfaces. NVENC can
        // consume these directly and convert to 4:2:0. AMF's format map in
        // this release accepts BGR0 but rejects BGRA. Use system-memory NV12
        // for AMF, QSV, scaling and cross-adapter NVENC.
        bool direct = codec == DesktopCodec.Nvenc && !download &&
            width == screenWidth && height == screenHeight;
        string pixelFormat = codec == DesktopCodec.X264 ? "yuv420p" : "nv12";
        string scale = FormattableString.Invariant($"scale={width}:{height}:flags=fast_bilinear,format={pixelFormat},setsar=1");
        // A 4K BGRA source is ~32 MiB per frame, even when downscaling.
        // Parallelize conversion within a frame, without queuing extra frames.
        int threads = fps == 60 && screenWidth * screenHeight > 1920 * 1080 && !(direct && dxgi)
            ? Math.Min(8, Environment.ProcessorCount) : 2;
        string source = dxgi
            ? string.Format(CultureInfo.InvariantCulture,
                "-filter_complex_threads {4} -filter_complex ddagrab=output_idx=0:framerate={0}:draw_mouse=1:" +
                "dup_frames=1:output_fmt=bgra:video_size={1}x{2}{3}[screen] -map [screen]",
                fps, screenWidth, screenHeight, direct ? "" : ",hwdownload,format=bgra," + scale, threads)
            : string.Format(CultureInfo.InvariantCulture,
                "-f gdigrab -framerate {0} -draw_mouse 1 -offset_x 0 -offset_y 0 -video_size {1}x{2} " +
                "-i desktop -map 0:v:0 -filter_threads {4} -vf {3}", fps, screenWidth, screenHeight, scale, threads);

        // Preserve the existing rates within 1080p. Beyond it, use area so a
        // wide or rotated native screen gets an appropriate bitrate.
        int rate = (width * height) switch
        {
            _ when width <= 1920 && height <= 1080 => height <= 720 ? 6000 : fps == 60 ? 18000 : 11000,
            <= 1280 * 720 => 6000,
            <= 1920 * 1080 => fps == 60 ? 18000 : 11000,
            <= 2560 * 1440 => fps == 60 ? 30000 : 20000,
            _ => fps == 60 ? 60000 : 40000
        };
        string bitrate = FormattableString.Invariant($" -b:v {rate}k");
        string encoder = codec switch
        {
            DesktopCodec.Nvenc => "-c:v h264_nvenc -preset p2 -tune ull -rgb_mode yuv420 -rc cbr " +
                "-rc-lookahead 0 -zerolatency 1 -delay 0 -forced-idr 1" + bitrate,
            DesktopCodec.Qsv => "-c:v h264_qsv -preset veryfast -async_depth 1 -look_ahead 0 " +
                "-idr_interval 0 -forced_idr 1 -repeat_pps 0" + bitrate,
            DesktopCodec.Amf => "-c:v h264_amf -usage ultralowlatency -quality speed -rc cbr " +
                "-preanalysis 0 -frame_skipping 0 -header_spacing " + fps.ToString(CultureInfo.InvariantCulture) + bitrate,
            DesktopCodec.X264 => "-c:v libx264 -preset ultrafast -tune zerolatency -sc_threshold 0 " +
                "-crf 21 -x264-params aud=1:repeat-headers=1:annexb=1",
            _ => throw new ArgumentOutOfRangeException(nameof(codec))
        };

        // QSV and AMF make SPS/PPS available as extradata. Put these before
        // keyframes if missing. FFmpeg 7.1's aud=insert unconditionally adds
        // an AUD, so strip any encoder-supplied delimiters first.
        string headers = codec is DesktopCodec.Qsv or DesktopCodec.Amf ? "dump_extra=freq=keyframe," : "";
        return string.Format(CultureInfo.InvariantCulture,
            "-hide_banner -nostdin -loglevel error -xerror {0} -an -sn -dn -fps_mode passthrough " +
            "{1} -profile:v high -flags:v +cgop -bf 0 -g {2} -maxrate {3}k -bufsize {4}k " +
            "-bsf:v {5}filter_units=remove_types=9,h264_metadata=aud=insert -flush_packets 1 -f h264 pipe:1",
            source, encoder, fps, rate, rate / 2, headers);
    }
}
