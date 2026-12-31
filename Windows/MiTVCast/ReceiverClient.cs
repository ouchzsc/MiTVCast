using System.Diagnostics;
using System.IO;

namespace MiTVCast;

internal interface IPlaybackControls
{
    Task CastAsync(VideoServer movie, int remaining, CancellationToken token);
    Task PlayAsync(CancellationToken token);
    Task PauseAsync(CancellationToken token);
    Task StopAsync(CancellationToken token);
    Task SeekAsync(int seconds, CancellationToken token);
}

// Commands, heartbeats and stream restarts share a single socket. Directory browsing has its own.
internal sealed class ReceiverClient : IPlaybackControls, IDisposable
{
    private readonly Renderer target;
    private readonly ReceiverSocket socket = new(false);
    private readonly Stopwatch heartbeat = new();
    private (string state, int elapsed, int duration, string uri) current;
    private bool pending;
    private IOException? failure;
    private Task? reader;

    public ReceiverClient(Renderer target) => this.target = target;

    public async Task CastAsync(VideoServer movie, int remaining, CancellationToken token)
    {
        if (movie.Offset > 604800) throw new IOException("电视端不支持跳转到超过 7 天的位置。");
        if (reader == null) await socket.ConnectAsync(target, token);
        if (failure != null) throw failure;
        int duration = Math.Min(604800, Math.Max(0, remaining));
        current = ("TRANSITIONING", 0, duration, movie.Url.AbsoluteUri);
        pending = true;
        heartbeat.Restart();
        reader ??= ListenAsync(token);
        await socket.SendAsync(new
        {
            op = "load", url = movie.Url.AbsoluteUri, title = TVMessage.Clean(movie.Title), duration,
            live = movie.Live, offset = movie.Offset
        }, token);
    }

    public Task PlayAsync(CancellationToken token) => socket.SendAsync(new { op = "play" }, token);
    public Task PauseAsync(CancellationToken token) => socket.SendAsync(new { op = "pause" }, token);
    public Task StopAsync(CancellationToken token) => socket.SendAsync(new { op = "stop" }, token);
    public Task SeekAsync(int seconds, CancellationToken token) =>
        socket.SendAsync(new { op = "seek", seconds = Math.Min(604800, Math.Max(0, seconds)) }, token);

    private async Task ListenAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var reply = await socket.ReadAsync(token);
                string? state = reply.Text("state"), url = reply.Text("url");
                if (reply.Operation != "state" || url == null || reply.Number("elapsed") is not int elapsed ||
                    reply.Number("duration") is not int duration ||
                    state is not ("PLAYING" or "PAUSED_PLAYBACK" or "STOPPED" or "TRANSITIONING" or "ERROR"))
                    throw new IOException("电视端返回了无效的播放状态。");
                // Idle and old-stream updates can already be in flight when we send a new load.
                if (pending && url != current.uri && !(state == "ERROR" && url == "")) continue;
                if (state == "ERROR") throw new IOException("电视端播放失败：" +
                    TVMessage.Clean(reply.Text("error") ?? "", "请检查视频格式和网络连接。"));
                pending = false;
                current = (state, elapsed, duration, url);
                heartbeat.Restart();
            }
        }
        catch (Exception ex)
        {
            failure = ex as IOException ?? new IOException("电视端已断开，请重新投屏。", ex);
        }
    }

    public (string state, int elapsed, int duration, string uri) Snapshot()
    {
        if (failure != null) throw failure;
        if (!heartbeat.IsRunning || heartbeat.Elapsed.TotalSeconds >= 6)
            throw new IOException("电视端播放状态超时，请检查连接或重新投屏。");
        return current;
    }

    public void Dispose() => socket.Dispose();
}
