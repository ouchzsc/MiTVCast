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
    internal const int Rate = 30, BytesPerSecond = 48000 * 4;
    internal static bool Accepts(Uri? uri) => uri is { IsAbsoluteUri: true }
        && OnlineFeed.ValidUrl(uri.OriginalString) != null;

    internal static string Arguments(Uri uri, int offset)
    {
        if (!Accepts(uri) || offset < 0) throw new ArgumentException("无效的视频地址。");
        string seek = offset > 0 ? "-ss " + offset.ToString(CultureInfo.InvariantCulture) + " " : "";
        // The HTTP protocol does not recognize tls_verify. Enable it for HTTPS.
        string tls = uri.Scheme == "https" ? "-tls_verify 1 " : "";
        // In particular, HLS child URLs may not open files, pipes, data or concat inputs.
        return "-hide_banner -nostdin -nostats -max_alloc 134217728 " +
            "-protocol_whitelist http,https,tcp,tls -format_whitelist hls,mov,mpegts,aac " +
            "-rw_timeout 15000000 -max_pixels 33554432 -threads 4 -probesize 4194304 -analyzeduration 3000000 " +
            tls + seek + "-i \"" + uri.AbsoluteUri + "\" " +
            "-map 0:V:0 -map 0:a:0? -sn -dn -map_metadata -1 -filter_threads 2 " +
            $"-c:v rawvideo -pix_fmt bgra -threads:v 1 -vf \"fps={Rate}," +
            // Preserve display aspect for anamorphic broadcast video. WPF needs square pixels.
            "scale='max(2,trunc(min(1280,min(ih,720)*dar)/2)*2)':'max(2,trunc(min(min(ih,720),1280/dar)/2)*2)',setsar=1\" " +
            "-af aresample=48000:async=1:first_pts=0 -c:a pcm_s16le -ac 2 -ar 48000 " +
            "-audio_preload 180000 -f avi pipe:1";
    }

    internal static void Decode(Uri uri, int offset, CancellationToken token, Action<int> duration,
        Action<byte[], int, int> video, Action<byte[], int> audio)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe"),
            Arguments(uri, offset))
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
            ReadFrames(input, token, (bytes, width, height) =>
            {
                int length = Volatile.Read(ref total);
                if (!published && length > 0) { duration(length); published = true; }
                video(bytes, width, height);
            }, audio);
            process.WaitForExit();
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0) throw new IOException();
            if (!published && total > 0) duration(total);
        }
        finally { Stop(); }
    }

    // Only the unindexed AVI generated above, never a network file. The pipe
    // interleaves both tracks, so a blocked reader also backpressures FFmpeg.
    private static void ReadFrames(BinaryReader input, CancellationToken token,
        Action<byte[], int, int> video, Action<byte[], int> audio)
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
        int width = BitConverter.ToInt32(header, 36), height = BitConverter.ToInt32(header, 40);
        if (width is < 1 or > 1280 || height is < 1 or > 720) throw new InvalidDataException();
        for (int i = 0; ; i++)
        {
            string tag = Tag();
            int size = input.ReadInt32();
            if (tag == "LIST" && Tag() == "movi") break;
            if (i > 16 || size < 4 || size > 65536) throw new InvalidDataException();
            input.ReadBytes(size - (tag == "LIST" ? 4 : 0) + (size & 1));
        }

        var pixels = new byte[width * height * 4];
        var pcm = new byte[65536];
        bool displayed = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            string tag = Tag();
            if (tag.Length == 0 && displayed) return;
            int count = input.ReadInt32();
            if (tag == "00dc" && count == 0) continue;
            bool picture = tag == "00dc" && count == pixels.Length;
            if (!picture && (tag != "01wb" || count <= 0 || count > pcm.Length || count % 4 != 0))
                throw new InvalidDataException();
            byte[] buffer = picture ? pixels : pcm;
            int got = 0;
            while (got < count)
            {
                int n = input.Read(buffer, got, count - got);
                if (n == 0) throw new EndOfStreamException();
                got += n;
            }
            if (picture)
            {
                video(pixels, width, height);
                displayed = true;
            }
            else audio(pcm, count);
        }
    }
}
