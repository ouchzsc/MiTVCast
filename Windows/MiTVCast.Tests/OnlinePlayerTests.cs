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

        byte[] values = { 0, 128, 254, 127, 42, 0 };
        OnlinePlayerAudio.Adjust(values, 4, 50);
        Check(values.SequenceEqual(new byte[] { 0, 192, 255, 63, 42, 0 }), "Signed PCM gain only affects the current audio block");
        OnlinePlayerAudio.Adjust(values, 6, 0);
        Check(values.All(n => n == 0), "Mute zeros the private stream without a system mixer change");

        if (!MediaTools.Available) return;
        using var media = new Media();
        using var timeout = new CancellationTokenSource(20000);
        foreach (string file in new[] { "movie.mp4", "vod.m3u8" })
        {
            int frames = 0, duration = 0, bytes = 0;
            bool sizes = true;
            OnlinePlayerDecoder.Decode(media.Url(file), 1, timeout.Token, n => duration = n,
                (data, w, h) => { frames++; sizes &= w == 180 && h == 90 && data.Length == w * h * 4; },
                (data, n) => bytes += n);
            Check(sizes && frames is >= 54 and <= 65 && duration == 3 && bytes is > 325000 and < 444000,
                "Loopback " + file + " seeks to 1s and decodes two remaining seconds of anamorphic video and PCM");
        }

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        int live = 0;
        try
        {
            OnlinePlayerDecoder.Decode(media.Url("live.m3u8"), 0, cancel.Token, _ => { },
                (_, _, _) => { if (++live == 4) cancel.Cancel(); }, (_, _) => { });
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Check(live == 4 && !timeout.IsCancellationRequested, "Live playlist stops promptly on viewer cancellation");
    }

    private sealed class Media : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly Dictionary<string, byte[]> files = new();
        private readonly Task requests;
        internal Uri Url(string file) => new($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/{file}");

        internal Media()
        {
            string folder = Path.Combine(Path.GetTempPath(), "MiTVCast-player-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                Generate(folder, "-f lavfi -i testsrc2=d=3:s=160x90:r=24,setsar=9/8 -f lavfi -i anullsrc=r=48000:cl=stereo " +
                    "-t 3 -c:v libx264 -preset ultrafast -threads 1 -g 24 -c:a aac -movflags +faststart movie.mp4");
                Generate(folder, "-i movie.mp4 -c copy -hls_time 1 -hls_list_size 0 vod.m3u8");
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
                while (true)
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
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        }

        public void Dispose()
        {
            listener.Stop();
            requests.GetAwaiter().GetResult();
        }
    }
}
