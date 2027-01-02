using System.IO;
using System.Net.Sockets;
using System.Web.Script.Serialization;

namespace MiTVCast.Tests;

internal static class OnlineCastTests
{
    private static string Hello(string receiverID, object onlineCast) =>
        new JavaScriptSerializer().Serialize(new { op = "hello", version = 1, receiverID, onlineCast });

    private static object State(string id, string state, string error = "") =>
        new { op = "onlineState", id, state, elapsed = 0, duration = 0, error };

    private static async Task<bool> ClosedWithoutCommand(SocketTV.Connection peer)
    {
        try { await peer.ReadAsync(); return false; }
        catch (EndOfStreamException) { return true; }
        catch (IOException ex) when (ex.InnerException is SocketException
               { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted }) { return true; }
    }

    private static async Task<string> Rejected(Task sending)
    {
        try { await sending; throw new Exception("Unexpected online cast success"); }
        catch (IOException ex) { return ex.Message; }
    }

    internal static async Task RunAsync(Action<bool, string> check)
    {
        // The only peer is SocketTV on loopback. Media URLs are frame data, never fetched.
        using var tv = new SocketTV();
        var channel = new OnlineEntry("测试频道", "频道组", new Uri("https://8.8.8.8/live.M3U8?a=1&b=2"));
        var movie = new OnlineEntry("电影", "电影组", new Uri("https://8.8.8.8/movie.mp4"));
        var episode = new OnlineEntry("第 3 集", "路线 A", new Uri("https://8.8.8.8/show/3"), isHls: true);
        string hello = Hello(tv.ID, 1);
        var ids = new HashSet<Guid>();
        foreach (var (entry, title, live, hls) in new[]
        {
            (channel, channel.Title, true, true), (movie, movie.Title, false, false),
            (episode, "测试剧集 · 第 3 集", false, true),
            (movie, new string('片', 511) + "\U0001F3AC", false, false)
        })
        {
            using var timeout = new CancellationTokenSource(6000);
            var states = new List<string>();
            var selected = new OnlineEntry(title, entry.Group, entry.Url, isHls: entry.IsHls);
            var sending = OnlineCast.SendAsync(tv.Target, selected, live, remote => states.Add(remote.State), timeout.Token);
            using var peer = await tv.AcceptAsync(hello);
            var load = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(await peer.ReadAsync());
            string id = (string)load["id"];
            check(load.Count == 6 && (string)load["op"] == "loadOnline" &&
                Guid.TryParseExact(id, "D", out var uuid) && uuid != Guid.Empty && ids.Add(uuid) &&
                (string)load["url"] == entry.Url.AbsoluteUri &&
                (string)load["title"] == (title.Length > 512 ? new string('片', 511) : title) &&
                (bool)load["live"] == live && (bool)load["hls"] == hls,
                title.Length > 512 ? "repeated cast generates a new ID and truncates at a UTF-16 character boundary" :
                    $"online cast sends only the selected item and a fresh ID: {title}");

            if (live)
            {
                await peer.SendAsync(new { op = "state", state = "PLAYING", id, elapsed = 0, duration = 0, error = "" });
                await peer.SendAsync(new { op = "heartbeat" });
                string stale = Guid.NewGuid().ToString("D");
                await peer.SendAsync(State(stale, "TRANSITIONING"));
                await peer.SendAsync(State(stale, "PLAYING"));
                await peer.SendAsync(State(stale, "ERROR"));
                await peer.SynchronizeAsync();
                check(!sending.IsCompleted && states.Count == 0, "ordinary TV state and stale online IDs cannot acknowledge a cast");
                await peer.SendAsync(State(id, "TRANSITIONING"));
                await peer.SendAsync(State(id, "TRANSITIONING"));
                await peer.SendAsync(State(id, "PAUSED_PLAYBACK"));
                await peer.SynchronizeAsync();
                check(!sending.IsCompleted && states.SequenceEqual(new[] { "TRANSITIONING", "PAUSED_PLAYBACK" }),
                    "accepted once, still waiting for actual TV playback");
            }
            await peer.SendAsync(State(id, "PLAYING"));
            await peer.SynchronizeAsync();
            check(!sending.IsCompleted && states.Last() == "PLAYING", "PLAYING keeps the original control socket open");
            await peer.SendAsync(State(id, "STOPPED"));
            await sending;
            check(await ClosedWithoutCommand(peer), "TV stop ends the session without extra commands");
        }

        foreach (string greeting in new[] { tv.MultiGreeting, Hello(tv.ID, true), Hello(tv.ID, "1"), Hello(tv.ID, 2),
                     Hello(Guid.NewGuid().ToString("D"), 1) })
        {
            using var timeout = new CancellationTokenSource(6000);
            var sending = OnlineCast.SendAsync(tv.Target, movie, false, _ => { }, timeout.Token);
            using var peer = await tv.AcceptAsync(greeting);
            string message = await Rejected(sending);
            check(await ClosedWithoutCommand(peer), "no playback address sent to an incompatible or changed TV");
            if (greeting == tv.MultiGreeting)
                check(message.Contains("升级") || message.Contains("更新"), "legacy TV gets an actionable upgrade hint");
        }

        foreach (string result in new[] { "ERROR", "malformed", "disconnect", "cancel" })
        {
            using var cancel = new CancellationTokenSource(6000);
            var sending = OnlineCast.SendAsync(tv.Target, movie, false, _ => { }, cancel.Token);
            using var peer = await tv.AcceptAsync(hello);
            string id = new TVMessage(await peer.ReadAsync()).Text("id")!;
            await peer.SendAsync(State(id, "TRANSITIONING"));
            if (result == "cancel")
            {
                await peer.SynchronizeAsync();
                cancel.Cancel();
                try { await sending; throw new Exception("Online cast ignored cancellation"); }
                catch (OperationCanceledException) { }
                check(await ClosedWithoutCommand(peer), "cancelling the wait does not stop TV playback");
                continue;
            }
            if (result == "disconnect")
            {
                await peer.SynchronizeAsync();
                peer.Dispose();
            }
            else if (result == "malformed")
                await peer.SendAsync(new { op = "onlineState", id, state = "PLAYING", elapsed = "0", duration = 0, error = "" });
            else await peer.SendAsync(State(id, result, "https://example.invalid/?private-value"));
            string error = await Rejected(sending);
            check(!string.IsNullOrWhiteSpace(error) && !error.Contains("private-value") && !error.Contains("https://"),
                $"online cast {result} fails without disclosing the URL or raw TV error");
        }

        foreach (var item in new[]
        {
            new OnlineEntry("目录", "", movie.Url, isFolder: true),
            new OnlineEntry("站点", "", movie.Url, isSite: true),
            new OnlineEntry("本地", "", new Uri("http://127.0.0.1/private.mp4")),
            new OnlineEntry("局域网", "", new Uri("https://192.168.1.1/a.m3u8")),
            new OnlineEntry("凭据", "", new Uri("https://user:private-value@8.8.8.8/video.mp4")),
            new OnlineEntry("过长", "", new Uri("https://8.8.8.8/a.mp4?" + new string('a', 4096)))
        })
        {
            using var timeout = new CancellationTokenSource(2000);
            string error = await Rejected(OnlineCast.SendAsync(tv.Target, item, false, _ => { }, timeout.Token));
            check(!error.Contains("private-value"), $"online cast rejects an unsafe selection before handoff: {item.Title}");
        }
    }
}
