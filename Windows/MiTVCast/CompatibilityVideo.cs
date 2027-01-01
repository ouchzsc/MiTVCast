using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;

namespace MiTVCast;

// Opt-in fallback for Windows installations that lack the source decoder.
// Finalize a regular MP4 before handing it to MediaElement so the timeline remains seekable.
internal static class CompatibilityVideo
{
    private const long MaxInput = 16L << 30;
    private const long MaxOutput = 2_000_000_000;
    private static readonly string Tool = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe");

    internal static bool ValidSource(Uri source)
    {
        if (source == null || !source.IsAbsoluteUri || source.UserInfo != "") return false;
        if (source.IsFile)
        {
            string path = source.LocalPath;
            if (source.IsUnc || path.Length < 3 || path[1] != ':' || path.IndexOf(':', 2) >= 0 ||
                path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;
        }
        else if (source.Scheme != Uri.UriSchemeHttp || source.Host.Length == 0) return false;
        try { return VideoServer.Formats.ContainsKey(Extension(source)); }
        catch (ArgumentException) { return false; }
    }

    private static string Extension(Uri source) =>
        Path.GetExtension(source.IsFile ? source.LocalPath : source.AbsolutePath).ToLowerInvariant();

    private static string? Demuxer(Uri source) => Extension(source) switch
    {
        ".mkv" or ".webm" => "matroska",
        ".mp4" or ".mov" or ".m4v" => "mov -enable_drefs 0 -use_absolute_path 0",
        _ => null
    };

    internal static bool Supported(Uri source) => ValidSource(source) && Demuxer(source) != null && File.Exists(Tool);


    // Windows MediaElement commonly refuses Matroska or produces a silent picture
    // for E-AC-3. A seekable MP4 with the original AVC video avoids a full re-encode.
    internal static bool PreferFast(Uri source) => Supported(source) && Extension(source) == ".mkv";

    private static string Input(Uri source)
    {
        if (!ValidSource(source) || Demuxer(source) is not string format) throw new NotSupportedException();
        string input = source.IsFile ? "\"" + source.LocalPath + "\"" : "pipe:0";
        string protocol = source.IsFile ? "file" : "pipe";
        return $"-hide_banner -nostdin -n -nostats -protocol_whitelist {protocol} -f {format} " +
            $"-threads 4 -max_pixels 33554432 -i {input}";
    }

    internal static string Arguments(Uri source, string output, int? subtitle = null, bool copy = false)
    {
        string video = copy ? "-c:v copy " :
            "-filter_threads 2 -vf \"scale='min(1280,iw)':'min(720,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2\" " +
            "-c:v libx264 -threads 4 -preset veryfast -pix_fmt yuv420p -crf 22 -g 60 -maxrate 4500k -bufsize 9000k ";
        return Input(source) + " -v quiet -progress pipe:2 -map 0:V:0 -map 0:a:0? " +
            "-map_metadata -1 -map_chapters -1 -sn -dn " + video +
            "-c:a aac -aac_coder fast -ac 2 -ar 48000 -b:a 160k -fs " + (copy ? MaxInput : MaxOutput) +
            " -f mp4 \"" + output + "\"" + SubtitleOutput(subtitle);
    }

    // A separate in-memory output preserves text on the same clock as the A/V,
    // without depending on an installed MP4 subtitle renderer or writing user text to disk.
    private static string SubtitleOutput(int? index) => index == null ? "" :
        $" -map 0:{index} -vn -an -dn -map_metadata -1 -map_chapters -1 -c:s srt -f srt pipe:1";

    internal static Task<(string path, SubtitleTrack? subtitles)?> TryPrepareFastAsync(
        Uri source, IProgress<int> progress, CancellationToken token) =>
        PrepareAsync(source, progress, token, copy: true);

    internal static async Task<(string path, SubtitleTrack? subtitles)> PrepareWithSubtitlesAsync(
        Uri source, IProgress<int> progress, CancellationToken token) =>
        await PrepareAsync(source, progress, token, copy: false).ConfigureAwait(false) ?? throw new IOException();

    internal static Task<SubtitleTrack?> ReadSubtitlesAsync(Uri source, CancellationToken cancel) =>
        Task.Run(async () =>
        {
            if (!Supported(source)) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            using var pin = source.IsFile ? VideoServer.Open(source.LocalPath) : null;
            string info = await ProbeAsync(source, timeout.Token).ConfigureAwait(false);
            int? index = EmbeddedSubtitles.Select(info);
            if (index == null) return null;
            var text = await RunAsync(source, Input(source) + " -v quiet" + SubtitleOutput(index),
                null, timeout.Token).ConfigureAwait(false);
            return SubtitleTrack.Parse(text);
        }, cancel);

    private static Task<(string path, SubtitleTrack? subtitles)?> PrepareAsync(
        Uri source, IProgress<int> progress, CancellationToken cancel, bool copy) =>
        Task.Run<(string path, SubtitleTrack? subtitles)?>(async () =>
        {
            if (!Supported(source)) throw new NotSupportedException();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromMinutes(45));
            var token = timeout.Token;
            using var pin = source.IsFile ? VideoServer.Open(source.LocalPath) : null;
            string info = await ProbeAsync(source, token).ConfigureAwait(false);
            if (copy && (!PreferFast(source) || pin?.Length > MaxInput ||
                !System.Text.RegularExpressions.Regex.IsMatch(info, @"(?m)^  Stream #0:\d+[^\r\n]*: Video: h264\b")))
                return null;
            var subtitle = EmbeddedSubtitles.Select(info);
            string path = Path.Combine(Path.GetTempPath(), "MiTVCast-" + Guid.NewGuid().ToString("N") + ".mp4");
            try
            {
                var text = await RunAsync(source, Arguments(source, path, subtitle, copy), progress, token).ConfigureAwait(false);
                // A size-limited mux can succeed with an incomplete but playable output.
                long length = new FileInfo(path).Length;
                if (length <= 0 || length >= (copy ? MaxInput : MaxOutput) - 1048576) throw new IOException();
                token.ThrowIfCancellationRequested();
                return (path, SubtitleTrack.Parse(text));
            }
            catch
            {
                Remove(path);
                throw;
            }
        }, cancel);

    private static async Task<string> ProbeAsync(Uri source, CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        return await RunAsync(source, Input(source), null, timeout.Token, probe: true).ConfigureAwait(false);
    }

    // Peer URLs are bearer leases. Only the HTTP client sees them. The decoder
    // can read a pinned local file or stdin, never a playlist or a second URL.
    private static async Task<string> RunAsync(Uri source, string args, IProgress<int>? progress,
        CancellationToken token, bool probe = false)
    {
        using var client = source.IsFile ? null : new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false, UseDefaultCredentials = false
        }) { Timeout = TimeSpan.FromSeconds(20) };
        using var response = client == null ? null :
            await client.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response != null && (response.StatusCode != HttpStatusCode.OK ||
            response.Content.Headers.ContentLength is <= 0 or > MaxInput)) throw new IOException();
        token.ThrowIfCancellationRequested();
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(Tool, args)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = !source.IsFile,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        process.StartInfo.EnvironmentVariables.Remove("FFREPORT");
        var metadata = new System.Text.StringBuilder();
        process.ErrorDataReceived += (_, e) =>
        {
            const string prefix = "out_time_us=";
            if (e.Data == null) return;
            if (probe && metadata.Length + e.Data.Length < 262144) metadata.AppendLine(e.Data);
            if (progress != null && e.Data.StartsWith(prefix, StringComparison.Ordinal) &&
                long.TryParse(e.Data.Substring(prefix.Length), out long us) && us > 0)
                progress.Report((int)Math.Min(int.MaxValue, us / 1000000));
        };
        if (!process.Start()) throw new IOException();
        using var abort = token.Register(() => { Kill(process); response?.Dispose(); });
        try
        {
            process.BeginErrorReadLine();
            var output = ReadTextAsync(process.StandardOutput.BaseStream, token);
            try
            {
                if (response != null)
                {
                    // A metadata probe normally exits after just a prefix of a peer stream.
                    process.Exited += (_, _) => response.Dispose();
                    process.EnableRaisingEvents = true;
                    try
                    {
                        using var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                        using var stdin = process.StandardInput.BaseStream;
                        var bytes = new byte[65536];
                        long received = 0;
                        int count;
                        while ((count = await input.ReadAsync(bytes, 0, bytes.Length, token).ConfigureAwait(false)) > 0)
                        {
                            received += count;
                            if (probe && received > 16 * 1024 * 1024) break;
                            if (received > MaxInput) throw new IOException();
                            await stdin.WriteAsync(bytes, 0, count, token).ConfigureAwait(false);
                        }
                        if (!probe && response.Content.Headers.ContentLength is long size && received != size)
                            throw new IOException();
                    }
                    catch (Exception ex) when (probe && (ex is IOException or ObjectDisposedException)) { }
                }
                process.WaitForExit();
                token.ThrowIfCancellationRequested();
                if (!probe && process.ExitCode != 0) throw new IOException();
            }
            finally { Kill(process); await output.ConfigureAwait(false); }
            return probe ? metadata.ToString() : await output.ConfigureAwait(false);
        }
        finally { Kill(process); }
    }

    private static async Task<string> ReadTextAsync(Stream stream, CancellationToken token)
    {
        const int limit = 4 * 1024 * 1024;
        using var data = new MemoryStream();
        var buffer = new byte[16384];
        int count;
        // Drain even on overflow so an oversized track cannot block the A/V muxer.
        while ((count = await stream.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) > 0)
            if (data.Length <= limit) data.Write(buffer, 0, count);
        return data.Length > limit ? "" : System.Text.Encoding.UTF8.GetString(data.GetBuffer(), 0, (int)data.Length);
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
    }

    internal static void Remove(string? path)
    {
        if (path == null) return;
        static bool Delete(string file)
        {
            try { File.Delete(file); return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
        // Windows can hold the last decoder handle for a moment after MediaElement.Close().
        if (!Delete(path)) _ = Task.Run(async () =>
        {
            for (int retry = 1; retry <= 5; retry++)
            {
                await Task.Delay(200 * retry).ConfigureAwait(false);
                if (Delete(path)) break;
            }
        });
    }
}
