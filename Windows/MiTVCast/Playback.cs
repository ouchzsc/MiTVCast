using System.Diagnostics;
using System.IO;

namespace MiTVCast;

internal enum PlaybackState { Loading, Playing, Paused, Finished, Replaced, NoData, Disconnected, Failed }

internal sealed class PlaybackMonitor
{
    private readonly string url;
    private bool started;
    private long previous;
    private double? lost;

    public PlaybackMonitor(Uri url) => this.url = url.AbsoluteUri;

    public PlaybackState Observe(string? state, string? uri, double time, long bytes)
    {
        bool progress = bytes > previous;
        previous = bytes;
        if (state is "STOPPED" or "NO_MEDIA_PRESENT" && (started || bytes > 0 && time >= 4))
            return PlaybackState.Finished;
        if (!string.IsNullOrEmpty(uri) && url != uri)
            return started || time >= 4 ? PlaybackState.Replaced : PlaybackState.Loading;
        if (bytes == 0 && time > 18) return PlaybackState.NoData;
        if (state == null && uri == null && !progress)
        {
            lost ??= time;
            if (time - lost > 30) return PlaybackState.Disconnected;
        }
        else lost = null;
        if (bytes == 0) return PlaybackState.Loading;
        if (state is "PAUSED" or "PAUSED_PLAYBACK")
        {
            started = true;
            return PlaybackState.Paused;
        }
        if (state == "PLAYING" || state == null && !started)
        {
            started = true;
            return PlaybackState.Playing;
        }
        return PlaybackState.Loading;
    }
}

// Accessed from the window dispatcher. A control operation invalidates any outstanding status read.
internal sealed class Playback : IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly IPlaybackControls remote;
    private readonly Renderer target;
    private readonly string path;
    private readonly LibraryVideo? selection;
    private VideoServer server;
    private PlaybackMonitor? monitor;
    private readonly Stopwatch clock = new();
    private double? lastPlaying;
    private double streamTime;
    private int revision;
    public int Duration { get; private set; }
    public int Elapsed { get; private set; }
    public bool Estimated { get; private set; }
    public long Bytes => server.Bytes;
    public PlaybackState State { get; private set; } = PlaybackState.Loading;
    public bool ReceiverStopped => remote is ReceiverClient client && client.Snapshot().state == "STOPPED";

    public Playback(Renderer target, string path, int duration, int? liveOffset, LibraryVideo? selection = null,
        Func<Playback, int, Task>? liveSeek = null)
    {
        this.target = target;
        this.path = path;
        this.selection = selection;
        Duration = duration;
        Elapsed = liveOffset ?? 0;
        server = new VideoServer(path, target, liveOffset, selection);
        remote = target.IsReceiver
            ? new ReceiverClient(target, selection?.RequestId, seconds => liveSeek?.Invoke(this, seconds) ?? SeekAsync(seconds))
            : new Transport(target);
    }

    public async Task StartAsync()
    {
        int version = revision;
        await remote.CastAsync(server, Duration - Elapsed, lifetime.Token);
        if (version != revision) return;
        Elapsed = server.Offset;
        monitor = new PlaybackMonitor(server.Url);
        clock.Restart();
    }

    public async Task PollAsync()
    {
        if (monitor == null) return;
        int version = revision;
        string? state = null, uri = null;
        int elapsed = 0, duration = 0;
        if (remote is ReceiverClient receiver)
        {
            (state, elapsed, duration, uri) = receiver.Snapshot();
            if (state == "STOPPED") { State = PlaybackState.Finished; return; }
        }
        else if (remote is Transport dlna)
        {
            try { state = await dlna.StateAsync(lifetime.Token); }
            catch (IOException) { }
            if (version != revision) return;
            try { (elapsed, duration, uri) = await dlna.PositionAsync(lifetime.Token); }
            catch (IOException) { }
            if (version != revision) return;
        }

        double time = clock.Elapsed.TotalSeconds;
        var next = server.EncodingFailed ? PlaybackState.Failed : monitor.Observe(state, uri, time, Bytes);
        if (next != PlaybackState.Loading) State = next;
        if (server.Live)
        {
            Estimated = elapsed <= 0;
            if (!Estimated) streamTime = elapsed;
            else if (lastPlaying != null) streamTime += time - lastPlaying.Value;
            lastPlaying = State == PlaybackState.Playing && state != "TRANSITIONING" ? time : null;
            Elapsed = server.Offset + (int)streamTime;
            if (Duration > 0) Elapsed = Math.Min(Duration, Elapsed);
        }
        else if (uri != null)
        {
            if (duration > 0) Duration = duration;
            Elapsed = elapsed;
        }
    }

    public async Task ToggleAsync()
    {
        revision++;
        if (State == PlaybackState.Paused)
        {
            await remote.PlayAsync(lifetime.Token);
            State = PlaybackState.Playing;
        }
        else
        {
            await remote.PauseAsync(lifetime.Token);
            State = PlaybackState.Paused;
        }
    }

    public async Task SeekAsync(int seconds)
    {
        revision++;
        if (!server.Live)
        {
            await remote.SeekAsync(seconds, lifetime.Token);
            Elapsed = seconds;
            return;
        }
        var next = new VideoServer(path, target, seconds, selection);
        server.Dispose();
        server = next;
        monitor = null;
        State = PlaybackState.Loading;
        lastPlaying = null;
        streamTime = 0;
        Estimated = false;
        Elapsed = seconds;
        await StartAsync();
    }

    public Task StopAsync()
    {
        revision++;
        return remote.StopAsync(lifetime.Token);
    }

    public void Dispose()
    {
        revision++;
        lifetime.Cancel();
        (remote as IDisposable)?.Dispose();
        server.Dispose();
        lifetime.Dispose();
    }
}
