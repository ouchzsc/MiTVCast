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

    internal static string Arguments(Uri source, string output)
    {
        if (!ValidSource(source) || Demuxer(source) is not string format) throw new NotSupportedException();
        // Never put the HTTP address, including any private path or query, on a process command line.
        string input = source.IsFile ? "\"" + source.LocalPath + "\"" : "pipe:0";
        string protocol = source.IsFile ? "file" : "pipe";
        return "-hide_banner -nostdin -n -v quiet -nostats -xerror -progress pipe:1 " +
            $"-protocol_whitelist {protocol} -f {format} -threads 4 -max_pixels 33554432 -i {input} " +
            "-map 0:V:0 -map 0:a:0? -map_metadata -1 -map_chapters -1 -sn -dn -filter_threads 2 " +
            "-vf \"scale='min(1280,iw)':'min(720,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2\" " +
            "-c:v libx264 -threads 4 -preset veryfast -pix_fmt yuv420p -crf 22 -g 60 -maxrate 4500k -bufsize 9000k " +
            "-c:a aac -ac 2 -ar 48000 -b:a 128k -fs 2000000000 -f mp4 \"" + output + "\"";
    }

    internal static Task<string> PrepareAsync(Uri source, IProgress<int> progress, CancellationToken cancel) =>
        Task.Run(async () =>
        {
            if (!Supported(source)) throw new NotSupportedException();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromMinutes(45));
            var token = timeout.Token;
            using var pin = source.IsFile ? VideoServer.Open(source.LocalPath) : null;
            using var client = source.IsFile ? null : new HttpClient(new HttpClientHandler
            {
                AllowAutoRedirect = false, UseProxy = false, UseCookies = false, UseDefaultCredentials = false
            }) { Timeout = TimeSpan.FromSeconds(20) };
            using var response = client == null ? null :
                await client.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response != null && (response.StatusCode != HttpStatusCode.OK ||
                response.Content.Headers.ContentLength is <= 0 or > MaxInput)) throw new IOException();
            token.ThrowIfCancellationRequested();
            string path = Path.Combine(Path.GetTempPath(), "MiTVCast-" + Guid.NewGuid().ToString("N") + ".mp4");
            try
            {
                using var process = new Process();
                process.StartInfo = new ProcessStartInfo(Tool, Arguments(source, path))
                {
                    CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = !source.IsFile,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                process.StartInfo.EnvironmentVariables.Remove("FFREPORT");
                process.OutputDataReceived += (_, e) =>
                {
                    const string prefix = "out_time_us=";
                    if (e.Data != null && e.Data.StartsWith(prefix, StringComparison.Ordinal) &&
                        long.TryParse(e.Data.Substring(prefix.Length), out long us) && us > 0)
                        progress.Report((int)Math.Min(int.MaxValue, us / 1000000));
                };
                if (!process.Start()) throw new IOException();
                using var abort = token.Register(() =>
                {
                    Kill(process);
                    response?.Dispose();
                    Remove(path);
                });
                try
                {
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    if (response != null)
                    {
                        // Also unblock a pending network read if FFmpeg rejects the input or hits its limit.
                        process.Exited += (_, _) => response.Dispose();
                        process.EnableRaisingEvents = true;
                        using var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                        using var stdin = process.StandardInput.BaseStream;
                        var bytes = new byte[65536];
                        long received = 0;
                        int count;
                        while ((count = await input.ReadAsync(bytes, 0, bytes.Length, token).ConfigureAwait(false)) > 0)
                        {
                            received += count;
                            if (received > MaxInput) throw new IOException();
                            await stdin.WriteAsync(bytes, 0, count, token).ConfigureAwait(false);
                        }
                        if (response.Content.Headers.ContentLength is long size && received != size) throw new IOException();
                    }
                    process.WaitForExit();
                    token.ThrowIfCancellationRequested();
                    // A size-limited mux can return success with a truncated but playable file.
                    long length = new FileInfo(path).Length;
                    if (process.ExitCode != 0 || length <= 0 || length >= MaxOutput - 1048576)
                        throw new IOException();
                    return path;
                }
                finally { Kill(process); }
            }
            catch
            {
                Remove(path);
                throw;
            }
        }, cancel);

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
