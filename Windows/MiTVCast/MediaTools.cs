using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;

namespace MiTVCast;

internal sealed class Preview
{
    public int Duration { get; set; }
    public string Codec { get; set; } = "";
    public bool Compatible { get; set; }
    public int? SubtitleStream { get; set; }
    public bool Recommended => Compatible && Codec is "AC-3" or "E-AC-3";
    public BitmapImage? Image { get; set; }
}

internal static class MediaTools
{
    private static readonly string Tool = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe");
    public static bool Available => File.Exists(Tool);

    // Force a container demuxer. Playlists and external track references must never resolve other files or URLs.
    private static string Demuxer(string extension) => extension.ToLowerInvariant() switch
    {
        ".mp4" or ".mov" or ".m4v" or ".3gp" => "mov -enable_drefs 0 -use_absolute_path 0",
        ".mkv" or ".webm" => "matroska",
        ".ts" or ".mts" or ".m2ts" => "mpegts",
        ".avi" => "avi", ".wmv" => "asf", ".flv" => "flv", ".ogv" => "ogg", ".rmvb" => "rm",
        _ => "mpeg"
    };

    private static Process Start(string args, bool pipeInput = false)
    {
        string protocol = pipeInput ? "pipe" : "file";
        return Process.Start(new ProcessStartInfo(Tool, $"-hide_banner -nostdin -protocol_whitelist {protocol} " + args)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardInput = pipeInput, RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8
        }) ?? throw new IOException("无法启动 FFmpeg。");
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
    }

    // For automatic previews the child receives only a bounded prefix of the verified file.
    // Pipe-only input and a fixed demuxer exclude playlists, file references and network protocols.
    internal static MemoryStream? Thumbnail(Stream file, string extension, CancellationToken token,
        ThumbnailProfile profile = ThumbnailProfile.Legacy)
    {
        if (!Available || token.IsCancellationRequested || !VideoServer.Formats.ContainsKey(extension)) return null;
        int width = ThumbnailImage.Width(profile);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(2500);
        using var proc = Start($"-v quiet -f {Demuxer(extension)} -threads 1 -max_pixels 33554432 " +
            "-probesize 2097152 -analyzeduration 1000000 -i pipe:0 -map 0:V:0 -frames:v 1 -an -sn " +
            $"-map_metadata -1 -filter_threads 1 -vf \"scale='min({width},iw)':'min({width * 9 / 16},ih)':force_original_aspect_ratio=decrease\" " +
            "-threads 1 -c:v mjpeg -q:v 3 -f image2pipe pipe:1", pipeInput: true);
        using var kill = timeout.Token.Register(() => Kill(proc));
        proc.BeginErrorReadLine();
        var pump = Task.Run(() =>
        {
            try
            {
                using var input = proc.StandardInput.BaseStream;
                byte[] block = new byte[65536];
                for (int left = 16 * 1024 * 1024; left > 0 && !timeout.IsCancellationRequested;)
                {
                    int n = file.Read(block, 0, Math.Min(left, block.Length));
                    if (n == 0) break;
                    input.Write(block, 0, n);
                    left -= n;
                }
            }
            catch (IOException) { /* The decoder stops reading after one frame. */ }
        });
        try
        {
            using var output = new MemoryStream();
            // The bounded, full-size still is re-encoded to its smaller wire limit.
            int maxFrame = profile == ThumbnailProfile.Backdrop ? 4 * 1024 * 1024 : 512 * 1024;
            var buffer = new byte[32768];
            int count;
            while ((count = proc.StandardOutput.BaseStream.Read(buffer, 0, buffer.Length)) != 0)
            {
                if (output.Length + count > maxFrame) return null;
                output.Write(buffer, 0, count);
            }
            proc.WaitForExit();
            return proc.ExitCode == 0 && !timeout.IsCancellationRequested && output.Length > 0
                ? new MemoryStream(output.ToArray(), writable: false) : null;
        }
        finally
        {
            Kill(proc);
            pump.GetAwaiter().GetResult();
        }
    }

    public static Preview Inspect(string path, CancellationToken token, bool metadataOnly = false)
    {
        var preview = new Preview();
        if (!Available || token.IsCancellationRequested) return preview;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(metadataOnly ? 2200 : 10000);
        try
        {
            using var pinned = VideoServer.Open(path);
            string extension = Path.GetExtension(path).ToLowerInvariant();
            // A thumbnail request already decoded its image. FFmpeg prints the
            // container metadata before looking for an output, even with none.
            string output = metadataOnly ? "" : " -map 0:V:0 -frames:v 1 -an -sn " +
                "-vf \"thumbnail=8,scale=960:600:force_original_aspect_ratio=decrease\" -c:v mjpeg -f image2pipe pipe:1";
            using var proc = Start($"-f {Demuxer(extension)} -i \"{path}\"" + output);
            using var registration = timeout.Token.Register(() => Kill(proc));
            var log = new StringBuilder();
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data != null && log.Length < 65536) log.AppendLine(e.Data);
            };
            proc.BeginErrorReadLine();
            using var buffer = new MemoryStream();
            proc.StandardOutput.BaseStream.CopyTo(buffer);
            proc.WaitForExit();
            var info = log.ToString().Split(new[] { "Stream mapping:" }, StringSplitOptions.None)[0];
            var duration = Regex.Match(info, @"Duration: (\d+:\d+:\d+)(\.\d+)?");
            if (Transport.Seconds(duration.Groups[1].Value) is int seconds)
                preview.Duration = seconds + (duration.Groups[2].Value.Any(c => c >= '1' && c <= '9') ? 1 : 0);
            string video = Regex.Match(info, @"Stream #0:\d+.*?Video: (\w+)").Groups[1].Value;
            string audio = Regex.Match(info, @"Stream #0:\d+.*?Audio: (\w+)").Groups[1].Value;
            preview.Compatible = extension is ".mp4" or ".mov" or ".m4v" &&
                video is "h264" or "hevc" && audio.Length != 0;
            if (preview.Compatible) preview.SubtitleStream = EmbeddedSubtitles.Select(info);
            preview.Codec = audio switch
            {
                "ac3" => "AC-3", "eac3" => "E-AC-3", _ => audio.ToUpperInvariant()
            };
            if (buffer.Length > 0 && proc.ExitCode == 0)
            {
                buffer.Position = 0;
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = buffer;
                image.EndInit();
                image.Freeze();
                preview.Image = image;
            }
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException or
            NotSupportedException or ArgumentException or UnauthorizedAccessException or FormatException)
        {
            // Unsupported local decoding should never prevent direct play.
        }
        return preview;
    }

    public static bool Transcode(string path, int offset, Action<byte[], int> send, CancellationToken token,
        int? subtitleStream = null)
    {
        if (token.IsCancellationRequested) return false;
        string seek = offset > 0 ? $"-ss {offset} -noaccurate_seek " : "";
        // Text subtitles need a container that preserves cues. Keep sparse subtitle
        // tracks from holding back the first video/audio packets for many seconds.
        string mux = subtitleStream is int index
            ? $"-map 0:{index} -c:s srt -disposition:s:0 default -map_metadata:g -1 -map_chapters -1 " +
              "-f matroska -live 1 -cluster_time_limit 1000 -max_interleave_delta 1000000"
            : "-muxdelay 0 -f mpegts";
        try
        {
            using var proc = Start("-loglevel error -readrate 1 -readrate_initial_burst 12 " +
                $"-f {Demuxer(".mp4")} {seek}-i \"{path}\" -map 0:V:0 -map 0:a:0 " +
                $"-c:v copy -c:a aac -profile:a aac_low -ar 48000 -ac 2 -b:a 192k {mux} pipe:1");
            using var registration = token.Register(() => Kill(proc));
            try
            {
                proc.BeginErrorReadLine();
                var stream = proc.StandardOutput.BaseStream;
                byte[] buffer = new byte[65536];
                int count;
                while ((count = stream.Read(buffer, 0, buffer.Length)) != 0) send(buffer, count);
                proc.WaitForExit();
                return proc.ExitCode == 0;
            }
            finally { Kill(proc); }
        }
        catch (Win32Exception) { return false; }
    }
}
