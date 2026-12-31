using System.IO;
using System.Net;
using System.Net.Http;
using System.Web.Script.Serialization;

namespace MiTVCast.Tests;

internal static class PlayerTests
{
    private static Uri Load(string json, string moviePath, int duration, int? offset)
    {
        var message = new TVMessage(json);
        var values = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
        if (values.Count != 6 || message.Operation != "load" || message.Text("title") != Path.GetFileNameWithoutExtension(moviePath) ||
            values["live"] is not bool live || live != offset.HasValue || message.Number("duration") != duration ||
            message.Number("offset") != (offset ?? 0) || !Uri.TryCreate(message.Text("url"), UriKind.Absolute, out var url))
            throw new Exception("Invalid MiTVCast TV load fields");

        // LanServer.kt accepts only a literal sender address, port and /UUID/video.ext.
        string extension = live ? ".ts" : Path.GetExtension(moviePath).ToLowerInvariant();
        if (url.Scheme != "http" || url.Authority != $"{IPAddress.Loopback}:{url.Port}" || url.UserInfo != "" ||
            url.Query != "" || url.Fragment != "" || url.Segments.Length != 3 ||
            !Guid.TryParseExact(url.Segments[1].TrimEnd('/'), "D", out _) || url.Segments[2] != "video" + extension)
            throw new Exception("Invalid MiTVCast TV media URL");
        return url;
    }

    public static async Task RunAsync(string moviePath, Action<bool, string> check)
    {
        using var tv = new SocketTV();
        using (var player = new Playback(tv.Target, moviePath, 24, null))
        {
            var accept = tv.AcceptAsync();
            await player.StartAsync();
            using var peer = await accept;
            var url = Load(await peer.ReadAsync(), moviePath, 24, null);
            Task State(string state, string uri, int elapsed) => peer.SendAsync(new
            {
                op = "state", state, url = uri, elapsed, duration = 25, error = ""
            });
            await State("STOPPED", "", 0);
            await State("PLAYING", "previous", 17);
            await peer.SynchronizeAsync();
            await player.PollAsync();
            check(player.State == PlaybackState.Loading && player.Elapsed == 0 && player.Duration == 24,
                "TV ignores idle and previous-stream updates until the new URL is confirmed");
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromSeconds(8)
            };
            var data = await http.GetByteArrayAsync(url);
            check(File.ReadAllBytes(moviePath).SequenceEqual(data), "TV load URL uses Android-compatible UUID and serves exact video bytes");
            await State("PLAYING", url.AbsoluteUri, 4);
            await peer.SynchronizeAsync();
            await player.PollAsync();
            check(player.State == PlaybackState.Playing && player.Elapsed == 4 && player.Duration == 25,
                "TV pushed position and duration update Windows playback");
            await player.ToggleAsync();
            check(new TVMessage(await peer.ReadAsync()).Operation == "pause", "TV pause");
            await State("PAUSED_PLAYBACK", url.AbsoluteUri, 5);
            await peer.SynchronizeAsync();
            await player.PollAsync();
            check(player.State == PlaybackState.Paused && player.Elapsed == 5, "TV pushed paused state");
            await player.ToggleAsync();
            await player.SeekAsync(14);
            var play = new TVMessage(await peer.ReadAsync());
            var seek = new TVMessage(await peer.ReadAsync());
            check(play.Operation == "play" && seek.Operation == "seek" && seek.Number("seconds") == 14,
                "TV resume and absolute seek on the original socket");
            await player.StopAsync();
            var stop = new TVMessage(await peer.ReadAsync());
            await State("STOPPED", "", 0);
            await peer.SynchronizeAsync();
            await player.PollAsync();
            check(stop.Operation == "stop" && player.State == PlaybackState.Finished, "TV stop and end of playback");
        }

        // Only inspect the load commands. No encoder is started without a GET.
        using (var live = new Playback(tv.Target, moviePath, 60, 5))
        {
            var accept = tv.AcceptAsync();
            await live.StartAsync();
            using var peer = await accept;
            var old = Load(await peer.ReadAsync(), moviePath, 55, 5);
            await live.SeekAsync(24);
            var next = Load(await peer.ReadAsync(), moviePath, 36, 24);
            check(old != next && live.Elapsed == 24, "TV live seek rotates URL on one socket and sends remaining duration");
            await peer.SendAsync(new { op = "state", state = "ERROR", url = next.AbsoluteUri, elapsed = 0, duration = 36, error = "解码失败" });
            bool failed = false;
            for (int i = 0; i < 100 && !failed; i++)
            {
                try { await live.PollAsync(); }
                catch (IOException ex) when (ex.Message.Contains("解码失败")) { failed = true; }
                if (!failed) await Task.Delay(20);
            }
            check(failed, "TV playback errors reach the Windows player");
        }

        using (var server = new VideoServer(moviePath, tv.Target))
        using (var client = new ReceiverClient(tv.Target))
        {
            var accept = tv.AcceptAsync("{\"op\":\"hello\",\"version\":2}");
            bool refused = false;
            try { await client.CastAsync(server, 24, CancellationToken.None); }
            catch (IOException ex) when (ex.Message.Contains("协议不兼容")) { refused = true; }
            using var peer = await accept;
            bool closed = false;
            try { await peer.ReadAsync(); }
            catch (IOException) { closed = true; }
            check(refused && closed, "incompatible TV receives no video URL");
        }
    }
}
