using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MiTVCast.Tests;

internal static class OnlinePlayerTests
{
    internal static void Run(Action<bool, string>? report = null)
    {
        void Check(bool result, string name)
        {
            if (report != null) report(result, name);
            else if (!result) throw new InvalidOperationException(name);
        }
        var movie = new Uri("https://example.test/test.mp4?token=one%20two&seek=1");
        Check(OnlinePlayerDecoder.Accepts(movie) &&
            !OnlinePlayerDecoder.Accepts(new Uri("file:///C:/a.mp4")) &&
            !OnlinePlayerDecoder.Accepts(new Uri("https://username:password@example.test/a.mp4")) &&
            !OnlinePlayerDecoder.Accepts(new Uri("ftp://example.test/movie.mp4")) &&
            !OnlinePlayerDecoder.Accepts(new Uri("https://example.test/test.mp4%0D%0A")) &&
            !OnlinePlayerDecoder.Accepts(new Uri("relative", UriKind.Relative)), "Online player accepts only valid HTTP(S) media URLs");
        string command = OnlinePlayerDecoder.Arguments(movie, 55);
        Check(command.Contains("-protocol_whitelist http,https,tcp,tls ") &&
            command.Contains("-format_whitelist hls,mov,mpegts,aac ") &&
            command.Contains("-tls_verify 1 -ss 55 -i \"" + movie.AbsoluteUri + "\"") &&
            command.EndsWith("-f avi pipe:1"), "Decoder restricts nested resources and uses one fixed output pipe");
        Check(command.Contains("-fps_mode passthrough") && !command.Contains("fps=") &&
            !command.Contains("1280") && !command.Contains("720"), "No forced frame rate or 720p scale in the online decoder");

        byte[] values = { 0, 128, 254, 127, 42, 0 };
        OnlinePlayerAudio.Adjust(values, 4, 50);
        Check(values.SequenceEqual(new byte[] { 0, 192, 255, 63, 42, 0 }), "Signed PCM gain only affects the current audio block");
        OnlinePlayerAudio.Adjust(values, 6, 0);
        Check(values.All(n => n == 0), "Mute zeros the private stream without a system mixer change");

        Check(OnlinePlayer.EndedEarly(8, 12) && !OnlinePlayer.EndedEarly(9, 12) && !OnlinePlayer.EndedEarly(8, 0),
            "A real cutoff still fails outside the existing three-second tolerance");

        var saved = new List<(int, int)>();
        var progress = new OnlineProgress(61, (elapsed, total) => saved.Add((elapsed, total)));
        progress.Report(0, 90, false);
        progress.Report(64, 0, true);
        progress.Checkpoint();
        Check(saved.Count == 0 && progress.RetryPosition == 61, "Opening and unknown durations preserve resume");
        progress.Report(63, 90, false);
        Check(saved.Count == 0, "Avoid persisting every timer tick");
        progress.Checkpoint();
        progress.Report(68, 90, false);
        progress.Report(24, 90, true);
        progress.Report(25, 90, true);
        progress.Checkpoint();
        Check(saved.SequenceEqual(new[] { (63, 90), (68, 90), (24, 90), (25, 90) }) && progress.RetryPosition == 25,
            "Pause, five-second checkpoints, backward seek and paused seek save exactly once");
        progress.Complete(90);
        progress.Checkpoint();
        Check(saved.Count == 5 && saved.Last() == (90, 90) && progress.RetryPosition == 0,
            "Closing after completion cannot restore an old position");

        if (!MediaTools.Available) return;
        using var media = new Media();
        using var timeout = new CancellationTokenSource(20000);
        foreach (string file in new[] { "movie.mp4", "vod.m3u8" })
        {
            int frames = 0, duration = 0, bytes = 0;
            bool sizes = true;
            var times = new List<long>();
            OnlinePlayerDecoder.Decode(media.Url(file), 1, timeout.Token, n => duration = n,
                (data, w, h, ms) => { times.Add(ms); frames++; sizes &= w == 182 && h == 90 && data.Length == 548 * h; },
                (data, n) => bytes += n);
            Check(sizes && frames is >= 47 and <= 49 && duration == 3 && bytes is > 325000 and < 444000,
                "Loopback " + file + " seeks to 1s and decodes two remaining seconds of anamorphic video and PCM");
            Check(times.First() == 0 && times.Zip(times.Skip(1), (a, b) => b - a).Skip(1).All(d => d is 41 or 42)
                && Math.Abs(times.Last() - bytes * 1000L / OnlinePlayerDecoder.BytesPerSecond) < 100,
                "Loopback " + file + " preserves 24 fps timestamps aligned with the audio after seeking");
        }
        var hd = new List<long>();
        bool resolution = true;
        OnlinePlayerDecoder.Decode(media.Url("hd.mp4"), 0, timeout.Token, _ => { },
            (data, w, h, ms) =>
            {
                hd.Add(ms);
                resolution &= w == 1920 && h == 1080 && data[0] < 10 && data[1] < 10 && data[2] > 240;
            }, (_, _) => { });
        Check(resolution && hd.Count == 30 && hd.Select((time, i) => Math.Abs(time - i * 1001.0 / 60)).Max() <= .51,
            "1080p at 60000/1001 fps follows original pixels and sub-second cadence");
        var variable = new List<long>();
        OnlinePlayerDecoder.Decode(media.Url("variable.mp4"), 0, timeout.Token, _ => { },
            (data, w, h, ms) => { variable.Add(ms); resolution &= w == 3840 && h == 2160; }, (_, _) => { });
        Check(resolution && variable.SequenceEqual(new long[] { 0, 40, 120, 160, 360 }),
            "4K variable-rate source emits five full-size pictures without interpolation or dropped timing gaps");
        var slow = new List<long>();
        long end = OnlinePlayerDecoder.Decode(media.Url("slow.mp4"), 0, timeout.Token, _ => { },
            (_, _, _, ms) => slow.Add(ms), (_, _) => { });
        Check(slow.SequenceEqual(new long[] { 0, 1000, 2000 }) && end == 3000,
            "The final silent frame remains visible for its entire second");

        var slides = new List<long>();
        byte[]? finalSlide = null;
        int length = 0;
        long slideEnd = OnlinePlayerDecoder.Decode(media.Url("slides.mp4"), 0, timeout.Token, seconds => length = seconds,
            (data, _, _, ms) => { slides.Add(ms); finalSlide = data.ToArray(); }, (_, _) => { });
        Check(slides.SequenceEqual(new long[] { 0, 4000, 8000 }) && length == 12 && slideEnd == 12000 &&
            !OnlinePlayer.EndedEarly((int)(slideEnd / 1000), length),
            "A four-second final frame completes at the decoded end instead of failing at its start");

        foreach (int seek in new[] { 9, 10, 11 })
        {
            var remaining = new List<long>();
            bool correct = true;
            long held = OnlinePlayerDecoder.Decode(media.Url("slides.mp4"), seek, timeout.Token, _ => { },
                (data, _, _, ms) => { remaining.Add(ms); correct &= data.SequenceEqual(finalSlide!); },
                (_, _) => throw new InvalidDataException());
            Check(correct && remaining.SequenceEqual(new long[] { 0 }) && held == (12 - seek) * 1000,
                "Seeking into the last slide recovers only that frame for the remaining time at " + seek);
        }
        bool failed = false;
        try
        {
            OnlinePlayerDecoder.Decode(media.Url("slides.mp4"), 12, timeout.Token, _ => { },
                (_, _, _, _) => throw new InvalidOperationException("Frame after EOF"), (_, _) => { });
        }
        catch (InvalidDataException) { failed = true; }
        Check(failed, "A seek at EOF cannot replay an expired picture");

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        int live = 0;
        try
        {
            OnlinePlayerDecoder.Decode(media.Url("live.m3u8"), 0, cancel.Token, _ => { },
                (_, _, _, _) => { if (++live == 4) cancel.Cancel(); }, (_, _) => { });
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Check(live == 4 && !timeout.IsCancellationRequested, "Live playlist stops promptly on viewer cancellation");
    }

    internal sealed class Media : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly Dictionary<string, byte[]> files = new();
        private readonly Task requests;
        private volatile bool stopping;
        internal Uri Url(string file) => new($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/{file}");

        internal Media()
        {
            string folder = Path.Combine(Path.GetTempPath(), "MiTVCast-player-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                Generate(folder, "-f lavfi -i testsrc2=d=3:s=160x90:r=24,setsar=91/80 -f lavfi -i anullsrc=r=48000:cl=stereo " +
                    "-t 3 -c:v libx264 -preset ultrafast -threads 1 -g 24 -c:a aac -movflags +faststart movie.mp4");
                Generate(folder, "-i movie.mp4 -c copy -hls_time 1 -hls_list_size 0 vod.m3u8");
                Generate(folder, "-f lavfi -i color=c=red:s=1920x1080:r=60000/1001 -frames:v 30 " +
                    "-c:v libx264 -preset ultrafast -threads 2 -movflags +faststart hd.mp4");
                Generate(folder, "-f lavfi -i color=s=64x36:r=1:d=3 -c:v libx264 -preset ultrafast -movflags +faststart slow.mp4");
                Generate(folder, "-f lavfi -i testsrc2=s=64x36:r=1/4:d=12 -c:v libx264 -preset ultrafast -movflags +faststart slides.mp4");
                Generate(folder, "-f lavfi -i color=c=blue:s=3840x2160:r=25:d=0.4 " +
                    "-vf \"select='eq(n,0)+eq(n,1)+eq(n,3)+eq(n,4)+eq(n,9)'\" -fps_mode vfr " +
                    "-c:v libx264 -preset ultrafast -threads 2 -movflags +faststart variable.mp4");
                foreach (string path in Directory.GetFiles(folder))
                    files["/" + Path.GetFileName(path)] = File.ReadAllBytes(path);
                files["/live.m3u8"] = Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(files["/vod.m3u8"])
                    .Replace("#EXT-X-ENDLIST", ""));
            }
            finally
            {
                foreach (string path in Directory.GetFiles(folder)) File.Delete(path);
                Directory.Delete(folder);
            }
            listener.Start();
            requests = Task.Run(Serve);
        }

        private static void Generate(string folder, string args)
        {
            var start = new ProcessStartInfo(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe"),
                "-nostdin -v error -n " + args)
                { WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true };
            using var process = Process.Start(start) ?? throw new IOException();
            if (!process.WaitForExit(10000)) { process.Kill(); throw new TimeoutException(); }
            if (process.ExitCode != 0) throw new IOException();
        }

        private async Task Serve()
        {
            try
            {
                while (!stopping)
                {
                    using var peer = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    try
                    {
                        peer.ReceiveTimeout = peer.SendTimeout = 2000;
                        using var socket = peer.GetStream();
                        using var reader = new StreamReader(socket, Encoding.ASCII);
                        var request = reader.ReadLine()?.Split(' ');
                        if (request == null || request.Length != 3 || !files.TryGetValue(request[1], out var bytes)) continue;
                        int start = 0;
                        while (reader.ReadLine() is { Length: > 0 } header)
                            if (header.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase))
                                int.TryParse(header.Substring(13).Split('-')[0], out start);
                        if (start < 0 || start >= bytes.Length) continue;
                        string status = start == 0 ? "200 OK" :
                            $"206 Partial Content\r\nContent-Range: bytes {start}-{bytes.Length - 1}/{bytes.Length}";
                        byte[] response = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nConnection: close\r\n" +
                            $"Accept-Ranges: bytes\r\nContent-Length: {bytes.Length - start}\r\n\r\n");
                        socket.Write(response, 0, response.Length);
                        socket.Write(bytes, start, bytes.Length - start);
                    }
                    catch (IOException) { /* Seeks and stops close an outstanding connection. */ }
                }
            }
            // On .NET Framework, Stop just before Accept raises InvalidOperationException.
            catch (Exception e) when (stopping && (e is SocketException or InvalidOperationException)) { }
        }

        public void Dispose()
        {
            stopping = true;
            listener.Stop();
            requests.GetAwaiter().GetResult();
        }
    }
}
