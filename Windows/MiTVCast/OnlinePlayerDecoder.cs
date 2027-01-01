using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace MiTVCast;

// The only input the renderer sees is the fixed raw-video/PCM stream from our
// bundled decoder. No browser, shell, subscription code or temporary movie.
internal static class OnlinePlayerDecoder
{
    internal const int BytesPerSecond = 48000 * 4;
    // Uncompressed BGR24 in AVI uses a four-byte-aligned DIB row.
    internal static int Stride(int width) => (width * 3 + 3) & ~3;

    internal static bool Accepts(Uri? uri) => uri is { IsAbsoluteUri: true }
        && OnlineFeed.ValidUrl(uri.OriginalString) != null;

    internal static string Arguments(Uri uri, int offset, bool preroll = false)
    {
        if (!Accepts(uri) || offset < 0) throw new ArgumentException("无效的视频地址。");
        string seek = offset > 0 ? "-ss " + offset.ToString(CultureInfo.InvariantCulture) + " " : "";
        if (preroll) seek += "-noaccurate_seek ";
        // The HTTP protocol does not recognize tls_verify. Enable it for HTTPS.
        string tls = uri.Scheme == "https" ? "-tls_verify 1 " : "";
        // In particular, HLS child URLs may not open files, pipes, data or concat inputs.
        return "-hide_banner -nostdin -nostats -max_alloc 134217728 " +
            "-protocol_whitelist http,https,tcp,tls -format_whitelist hls,mov,mpegts,aac " +
            "-rw_timeout 15000000 -max_pixels 33554432 -threads 4 -probesize 4194304 -analyzeduration 3000000 " +
            tls + seek + "-i \"" + uri.AbsoluteUri + "\" " +
            "-map 0:V:0 -map 0:a:0? -sn -dn -map_metadata -1 -filter_threads 2 " +
            // Pass each decoded picture exactly once. The millisecond time base lets AVI
            // represent unequal frame intervals with empty chunks instead of duplicate images.
            "-c:v rawvideo -pix_fmt bgr24 -threads:v 1 -fps_mode passthrough -enc_time_base:v 1:1000 " +
            "-vf \"scale='if(gt(sar,0),max(1,round(iw*sar)),iw)':ih,setsar=1\" " +
            "-af aresample=48000:async=1:first_pts=0 -c:a pcm_s16le -ac 2 -ar 48000 " +
            (preroll ? "-avoid_negative_ts disabled " : "") + "-audio_preload 180000 -f avi pipe:1";
    }

    internal static long Decode(Uri uri, int offset, CancellationToken token, Action<int> duration,
        Action<byte[], int, int, long> video, Action<byte[], int> audio)
    {
        int length = 0;
        long end = DecodeOnce(uri, offset, token, seconds => { length = seconds; duration(seconds); },
            video, audio, preroll: false);
        if (end > 0) return end;
        if (offset <= 0 || offset >= length) throw new InvalidDataException();

        // An accurate seek inside a held final frame discards it. Retry only a
        // clean, packet-free seek. Keep preroll pictures and audio off screen.
        byte[]? last = null;
        int w = 0, h = 0;
        long lastTick = 0;
        end = DecodeOnce(uri, offset, token, _ => { }, (pixels, width, height, ms) =>
        {
            // The alternating buffers are owned by this call until it returns.
            last = pixels;
            w = width;
            h = height;
            lastTick = ms;
        }, (_, _) => throw new InvalidDataException(), preroll: true);
        // Negative timestamps alone produce consecutive single-tick chunks.
        // Without a real hold after the last one, the source ended before the seek.
        if (last == null || end <= lastTick + 1) throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
        video(last, w, h, 0);
        return end;
    }

    private static long DecodeOnce(Uri uri, int offset, CancellationToken token, Action<int> duration,
        Action<byte[], int, int, long> video, Action<byte[], int> audio, bool preroll)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe"),
            Arguments(uri, offset, preroll))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.EnvironmentVariables.Remove("FFREPORT");
        using var process = Process.Start(start) ?? throw new IOException();
        void Stop()
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException) { }
        }
        using var registration = token.Register(Stop);
        try
        {
            // Never persist or display stderr: it can contain a signed URL.
            int total = 0;
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null || !e.Data.StartsWith("  Duration: ", StringComparison.Ordinal)) return;
                var m = Regex.Match(e.Data, @"^  Duration: (\d{2,3}):([0-5]\d):([0-5]\d)");
                if (m.Success && int.TryParse(m.Groups[1].Value, out int h) &&
                    int.TryParse(m.Groups[2].Value, out int min) && int.TryParse(m.Groups[3].Value, out int s))
                    Interlocked.CompareExchange(ref total, h * 3600 + min * 60 + s, 0);
            };
            process.BeginErrorReadLine();
            using var input = new BinaryReader(process.StandardOutput.BaseStream, Encoding.ASCII);
            bool published = false;
            long videoEnd = ReadFrames(input, token, (bytes, width, height, milliseconds) =>
            {
                int length = Volatile.Read(ref total);
                if (!published && length > 0) { duration(length); published = true; }
                video(bytes, width, height, milliseconds);
            }, audio);
            process.WaitForExit();
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0) throw new IOException();
            if (!published && total > 0) duration(total);
            return videoEnd;
        }
        finally { Stop(); }
    }

    // Only the unindexed AVI generated above, never a network file. The pipe
    // interleaves both tracks, so a blocked reader also backpressures FFmpeg.
    private static long ReadFrames(BinaryReader input, CancellationToken token,
        Action<byte[], int, int, long> video, Action<byte[], int> audio)
    {
        string Tag() => Encoding.ASCII.GetString(input.ReadBytes(4));
        void Require(string tag) { if (Tag() != tag) throw new InvalidDataException(); }
        Require("RIFF");
        input.ReadUInt32();
        Require("AVI ");
        Require("LIST");
        int hdrl = input.ReadInt32();
        if (hdrl < 52 || hdrl > 65536) throw new InvalidDataException();
        Require("hdrl");
        Require("avih");
        byte[] header = input.ReadBytes(hdrl - 8);
        // The bundled muxer puts the video strh first. Check its dwScale and
        // dwRate before counting each video chunk as a one-millisecond tick.
        if (header.Length != hdrl - 8 || header.Length < 108 || Encoding.ASCII.GetString(header, 72, 4) != "strh" ||
            Encoding.ASCII.GetString(header, 80, 4) != "vids")
            throw new InvalidDataException();
        int width = BitConverter.ToInt32(header, 36), height = BitConverter.ToInt32(header, 40);
        if (width < 1 || height < 1 || (long)width * height > 33554432) throw new InvalidDataException();
        for (int i = 0; ; i++)
        {
            string tag = Tag();
            int size = input.ReadInt32();
            if (tag == "LIST" && Tag() == "movi") break;
            if (i > 16 || size < 4 || size > 65536) throw new InvalidDataException();
            input.ReadBytes(size - (tag == "LIST" ? 4 : 0) + (size & 1));
        }

        // With zero packets the muxer can leave its placeholder time base.
        // Require the real millisecond time base before processing any data.
        string first = Tag();
        if (first.Length == 0) return 0;
        if (BitConverter.ToInt32(header, 100) != 1 || BitConverter.ToInt32(header, 104) != 1000)
            throw new InvalidDataException();
        var pixels = new byte[Stride(width) * height];
        var spare = new byte[pixels.Length];
        var pcm = new byte[65536];
        bool displayed = false;
        long milliseconds = 0;
        for (string tag = first; ; tag = Tag())
        {
            token.ThrowIfCancellationRequested();
            // Trailing empty ticks hold the last picture even for silent video.
            if (tag.Length == 0 && displayed) return milliseconds;
            int count = input.ReadInt32();
            if (tag == "00dc" && count == 0) { milliseconds++; continue; }
            bool picture = tag == "00dc" && count == pixels.Length;
            if (!picture && (tag != "01wb" || count <= 0 || count > pcm.Length || count % 4 != 0))
                throw new InvalidDataException();
            byte[] buffer = picture ? pixels : pcm;
            int got = 0;
            while (got < count)
            {
                // The FFmpeg stdout pipe emits 32 KiB blocks. Asking Windows to
                // pin the entire remaining 4K frame for each block stalls decoding.
                int n = input.Read(buffer, got, Math.Min(32768, count - got));
                if (n == 0) throw new EndOfStreamException();
                got += n;
            }
            if (picture)
            {
                video(pixels, width, height, milliseconds++);
                // At most one frame remains queued for presentation. The consumer
                // finishes using the previous buffer before returning this one.
                (pixels, spare) = (spare, pixels);
                displayed = true;
            }
            else audio(pcm, count);
        }
    }
}
