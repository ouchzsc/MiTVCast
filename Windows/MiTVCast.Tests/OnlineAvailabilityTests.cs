using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MiTVCast.Tests;

internal static class OnlineAvailabilityTests
{
    private enum Expected { Keep, Hide, Timeout, Cancel }

    internal static async Task RunAsync(Action<bool, string> check)
    {
        var secure = new Uri("https://media.invalid/a/list.m3u8");
        check(OnlineAvailability.Redirect(secure, "../clip.mp4") == new Uri("https://media.invalid/clip.mp4") &&
            OnlineAvailability.Redirect(secure, "http://media.invalid/clip.mp4") == null &&
            OnlineAvailability.Redirect(secure, "https://user@media.invalid/clip.mp4") == null &&
            OnlineAvailability.Redirect(secure, "ftp://media.invalid/clip.mp4") == null,
            "online checks resolve relative redirects and reject downgrades, credentials and non-HTTP targets");

        const string media = "200 OK\r\nContent-Type: video/mp4\r\nContent-Length: 8000000\r\n\r\n";
        const string pending = "200 OK\r\nContent-Type: application/vnd.apple.mpegurl\r\nContent-Length: 100\r\n\r\n";
        const string html = "Content-Type: text/html; charset=utf-8\r\n\r\n";
        static string Manifest(string lines) => "200 OK\r\nContent-Type: application/vnd.apple.mpegurl\r\n\r\n#EXTM3U\n" + lines;
        await Verify(Expected.Keep, ("HEAD /movie.MP4?v=2", media));
        foreach (int code in new[] { 403, 405 })
            await Verify(Expected.Keep, ($"HEAD /live/{code}", $"{code} Denied\r\n\r\n"), ($"GET /live/{code}", media));
        await Verify(Expected.Hide, ("HEAD /private.mp4", "405 Denied\r\n\r\n"), ("GET /private.mp4", "403 Denied\r\n\r\n"));
        foreach (int code in new[] { 401, 403, 404, 410 })
            await Verify(Expected.Hide, ($"GET /{code}.m3u8", $"{code} Unavailable\r\n\r\n"));
        foreach (int code in new[] { 429, 503 })
            await Verify(Expected.Keep, ($"HEAD /{code}.mp4", $"{code} Retry\r\n" + html));
        await Verify(Expected.Hide, ("HEAD /login.mp4", "200 OK\r\n" + html), ("GET /login.mp4", "200 OK\r\n" + html));
        await Verify(Expected.Keep, ("HEAD /good.mp4", "302 Found\r\nLocation: /login\r\n\r\n"),
            ("HEAD /login", "200 OK\r\n" + html), ("GET /good.mp4", media));
        await Verify(Expected.Hide, ("GET /loop.m3u8", "302 Found\r\nLocation: /loop.m3u8\r\n\r\n"));

        var master = Manifest("#EXT-X-STREAM-INF:BANDWIDTH=600000\nlow/index.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=1200000\nhigh/index.m3u8\n");
        var playlist = Manifest("#EXT-X-TARGETDURATION:8\n#EXTINF:8,\nfirst.ts?k=1\n#EXTINF:8,\nsecond.ts\n");
        await Verify(Expected.Keep,
                ("GET /start.M3U8?v=1", "302 Found\r\nLocation: /hls/master.m3u8\r\n\r\n"),
                ("GET /hls/master.m3u8", master), ("GET /hls/low/index.m3u8", playlist),
                ("HEAD /hls/low/first.ts?k=1", media));
        const string gone = "410 Gone\r\n\r\n";
        await Verify(Expected.Keep, ("GET /master.m3u8", master), ("GET /low/index.m3u8", gone),
            ("GET /high/index.m3u8", playlist), ("HEAD /high/first.ts?k=1", media));
        await Verify(Expected.Keep, ("GET /live.m3u8", playlist), ("HEAD /first.ts?k=1", gone),
            ("GET /first.ts?k=1", gone), ("HEAD /second.ts", media));
        await Verify(Expected.Hide, ("GET /dead.m3u8", playlist), ("HEAD /first.ts?k=1", gone),
            ("GET /first.ts?k=1", gone), ("HEAD /second.ts", gone), ("GET /second.ts", gone));
        await Verify(Expected.Timeout, ("GET /slow.m3u8", pending));
        await Verify(Expected.Cancel, ("GET /cancel.m3u8", pending));

        async Task Verify(Expected expected, params (string Request, string Response)[] routes)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var url = new Uri($"http://{listener.LocalEndpoint}{routes[0].Request.Split(' ')[1]}");
            using var cancel = new CancellationTokenSource();
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var seen = new List<string>();
            async Task ServeAsync()
            {
                while (!release.Task.IsCompleted)
                {
                    using var socket = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    using var stream = socket.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
                    if (await reader.ReadLineAsync().ConfigureAwait(false) is not string line) continue;
                    while (await reader.ReadLineAsync().ConfigureAwait(false) is { Length: > 0 }) { }
                    string request = line.Substring(0, line.LastIndexOf(' '));
                    seen.Add(request);
                    string response = routes.FirstOrDefault(r => r.Request == request).Response ?? "404 Missing\r\n\r\n";
                    int headers = response.IndexOf("\r\n", StringComparison.Ordinal);
                    byte[] bytes = Encoding.ASCII.GetBytes("HTTP/1.1 " + response.Insert(headers, "\r\nConnection: close"));
                    await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                    // Withhold every media byte until the probe returns. A buffering GET would hit the guard below.
                    if (response == pending || response == media && request.StartsWith("GET "))
                    {
                        if (expected == Expected.Cancel) cancel.Cancel();
                        await release.Task.ConfigureAwait(false);
                    }
                }
            }

            var serving = ServeAsync();
            bool? bad = null;
            try
            {
                var probe = OnlineAvailability.CheckLoopbackAsync(url, cancel.Token, expected == Expected.Timeout ? 500 : 10000);
                if (await Task.WhenAny(probe, serving, Task.Delay(4000)) != probe)
                    throw new Exception("Online check did not finish: " + routes[0].Request);
                bad = await probe;
            }
            catch (OperationCanceledException) when (expected == Expected.Cancel && cancel.IsCancellationRequested) { }
            finally
            {
                release.TrySetResult(true);
                listener.Stop();
                try { await serving; }
                catch (Exception ex) when (ex is InvalidOperationException or SocketException) { }
            }
            var allowed = routes.Select(r => r.Request).ToArray();
            check((expected == Expected.Cancel ? bad == null : bad == (expected == Expected.Hide)) &&
                seen.FirstOrDefault() == allowed[0] && new HashSet<string>(allowed).SetEquals(seen),
                $"online check {expected} for {allowed[0]}: " + string.Join(", ", seen));
        }
    }
}
