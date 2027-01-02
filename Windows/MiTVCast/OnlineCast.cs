using System.IO;
using System.Net;

namespace MiTVCast;

// The TV fetches the selected stream. Only the socket that sent loadOnline
// can control it; disconnecting the control bar never sends a stop command.
internal sealed class OnlineCast
{
    private const int SilenceMs = 6000;
    private static readonly string[] PrivateNames =
        { ".localhost", ".local", ".localdomain", ".lan", ".home", ".internal", ".arpa", ".onion" };

    private readonly ReceiverSocket socket;
    private readonly CancellationToken token;
    internal bool Live { get; }
    internal string State { get; private set; } = "";
    internal int Elapsed { get; private set; }
    internal int Duration { get; private set; }
    internal bool CanSeek => !Live && Duration > 0 && State is "PLAYING" or "PAUSED_PLAYBACK";

    private OnlineCast(ReceiverSocket socket, bool live, CancellationToken token)
    {
        this.socket = socket;
        this.token = token;
        Live = live;
    }

    internal Task ToggleAsync() => socket.SendAsync(new { op = State == "PLAYING" ? "pause" : "play" }, token);
    internal Task StopAsync() => socket.SendAsync(new { op = "stop" }, token);
    internal Task SkipAsync(int delta) => SeekAsync((long)Elapsed + delta);
    internal Task SeekAsync(long target)
    {
        if (!CanSeek) return Task.CompletedTask;
        // The TV accepts at most seven days in a seek command.
        int seconds = (int)Math.Max(0, Math.Min(Math.Min(Duration - 1, 604800), target));
        return socket.SendAsync(new { op = "seek", seconds }, token);
    }

    internal static async Task SendAsync(Renderer tv, OnlineEntry item, bool live,
        Action<OnlineCast> update, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!tv.IsReceiver || !TVMessage.IsID(tv.ReceiverID))
            throw new IOException("请重新搜索并选择 MiTVCast 电视。");
        if (item.IsFolder || item.IsSite)
            throw new IOException("请选择具体的频道、影片或一集。");

        using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
        timer.CancelAfter(SilenceMs);
        string? error;
        try
        {
            error = await HandOffAsync(tv, item, live, update, timer);
            timer.Token.ThrowIfCancellationRequested();
        }
        catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (Exception) when (timer.IsCancellationRequested)
        {
            throw new IOException("等待电视响应超时，请检查电视和网络。");
        }
        catch (Exception)
        {
            // DNS, WebSocket and JSON errors may contain the URL or peer-supplied text.
            throw new IOException("未能确认电视播放，请检查电视和网络后重试。");
        }
        if (error != null) throw new IOException(error);
    }

    private static async Task<string?> HandOffAsync(Renderer tv, OnlineEntry item, bool live,
        Action<OnlineCast> update, CancellationTokenSource timer)
    {
        var token = timer.Token;
        var url = item.Url;
        if (!OnlinePlayerDecoder.Accepts(url) || !DirectAddress(url) ||
            !await OnlineAvailability.IsPublicAsync(url, token))
            return "仅能投放不含账号密码的公网 HTTP 或 HTTPS 播放地址。";

        token.ThrowIfCancellationRequested();
        timer.CancelAfter(SilenceMs);
        using var socket = new ReceiverSocket(false);
        // ConnectAsync verifies that hello.receiverID still matches the selected TV.
        await socket.ConnectAsync(tv, token);
        if (!socket.SupportsOnlineCast)
            return "这台电视暂不支持在线播放，请升级电视端 MiTVCast 至 1.21 或更高版本。";

        string id = Guid.NewGuid().ToString("D");
        token.ThrowIfCancellationRequested();
        timer.CancelAfter(SilenceMs);
        await socket.SendAsync(new
        {
            op = "loadOnline", id, url = url.AbsoluteUri,
            title = TVMessage.Clean(item.PlaybackTitle, live ? "直播频道" : "在线视频"),
            live, hls = item.IsHls
        }, token);

        var remote = new OnlineCast(socket, live, token);
        timer.CancelAfter(SilenceMs);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var reply = await socket.ReadAsync(token);
            token.ThrowIfCancellationRequested();
            if (reply.Operation != "onlineState" || reply.Text("id") != id) continue;
            if (reply.Number("elapsed") is not int elapsed || reply.Number("duration") is not int duration || reply.Text("error") == null)
                return "电视返回的播放状态无效，请更新电视端后重试。";
            var state = reply.Text("state");
            if (state == "STOPPED") return null;
            if (state == "ERROR" || reply.Text("error") != "")
                return "电视无法播放此节目，请检查电视网络或更换片源。";
            if (state is not ("PLAYING" or "TRANSITIONING" or "PAUSED_PLAYBACK")) continue;
            // A long load can be healthy. Only a matching progress update
            // extends the wait, never an unrelated status or a heartbeat.
            timer.CancelAfter(SilenceMs);
            if (remote.State == state && remote.Elapsed == elapsed && remote.Duration == duration) continue;
            remote.State = state;
            remote.Elapsed = elapsed;
            remote.Duration = duration;
            update(remote);
        }
    }

    internal static bool DirectAddress(Uri url)
    {
        string host = url.DnsSafeHost.TrimEnd('.');
        if (PrivateNames.Any(suffix => host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))) return false;
        // Some providers encode a login in the query rather than the URI authority.
        foreach (string pair in url.Query.TrimStart('?').Split('&', ';'))
        {
            string key = Uri.UnescapeDataString(pair.Split('=')[0]).ToLowerInvariant();
            if (key is "username" or "user" or "password" or "passwd" or "pass" or "pwd") return false;
        }
        string path = url.AbsolutePath.ToLowerInvariant();
        if (path.EndsWith(".m3u") || path.EndsWith(".json") || path.EndsWith(".xml")) return false;
        if (!IPAddress.TryParse(host, out var address)) return true;
        // Match the TV's exclusions for non-routable literals in addition to
        // the shared local-address check (which also covers DNS results).
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (b.Length == 4)
            return !(b[0] == 192 && (b[1] == 0 && b[2] is 0 or 2 || b[1] == 88 && b[2] == 99) ||
                b[0] == 198 && (b[1] is 18 or 19 || b[1] == 51 && b[2] == 100) ||
                b[0] == 203 && b[1] == 0 && b[2] == 113);
        return (b[0] << 8 | b[1]) switch
        {
            0x2001 => b[2] >= 2 && !(b[2] == 0x0d && b[3] == 0xb8),
            0x2002 or 0x3ffe => false,
            0x3fff => b[2] >= 0x10,
            _ => b[0] is >= 0x20 and <= 0x3f
        };
    }
}
