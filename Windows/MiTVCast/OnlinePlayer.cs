using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MiTVCast;

internal sealed class OnlinePlayer : PlaybackSurface
{
    private Uri source;
    private readonly OnlineEntry[] channels = Array.Empty<OnlineEntry>();
    internal OnlineEntry? CurrentChannel { get; private set; }
    private readonly bool live;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly Stopwatch inactivity = new();
    private CancellationTokenSource? request;
    private MediaElement? native;
    private volatile bool paused;
    private volatile int volume;
    private int restoreVolume = 65;
    private bool ready, ended, closed, hidden;
    private int duration, elapsed;
    private readonly Stopwatch interaction = new();
    private Window? fullscreen;
    private WindowState savedState;
    private WindowStyle savedStyle;
    private readonly string provider;
    internal event Action? Closed;
    internal event Action<int, int>? Progress;
    private readonly OnlineProgress progress;

    internal OnlinePlayer(Uri url, string title, bool live, string provider, int resume = 0)
    {
        source = url;
        this.live = live;
        this.provider = VodSite.Label(provider, live ? "电视直播" : "在线影视");
        progress = new OnlineProgress(live ? 0 : resume, (time, length) => Progress?.Invoke(time, length));
        Background = Brushes.Black;
        Mute.Click += ToggleMute;
        Volume.ValueChanged += VolumeChanged;
        Expand.Click += Fullscreen;
        Previous.Click += SwitchChannel;
        Next.Click += SwitchChannel;
        Retry.Click += Restart;
        volume = (int)Volume.Value;
        ShowOnline(VodSite.Label(title, live ? "电视直播" : "在线视频"), this.provider, live);
        Back += Close;
        StopRequested += Close;
        ToggleRequested += Toggle;
        SeekRequested += Seek;
        timer.Tick += (_, _) => CheckProgress();
        Loaded += Open;
        Unloaded += (_, _) => Close();
    }

    // Snapshot only the filtered channels, so a refresh cannot change the next station.
    internal OnlinePlayer(OnlineEntry selected, OnlineEntry[] channels, string provider)
        : this(selected.Url, selected.Title, true, provider)
    {
        this.channels = channels;
        CurrentChannel = selected;
        if (channels.Length > 1) Tuning.Visibility = Visibility.Visible;
    }

    private void SwitchChannel(object sender, RoutedEventArgs e) => Tune(sender == Next ? 1 : -1);
    private void Tune(int step)
    {
        if (channels.Length < 2 || CurrentChannel == null) return;
        int index = Array.IndexOf(channels, CurrentChannel);
        CurrentChannel = channels[(index + channels.Length + step) % channels.Length];
        source = CurrentChannel.Url;
        ShowOnline(VodSite.Label(CurrentChannel.Title, "电视直播"), provider, true);
        if (IsLoaded) Start();
    }

    private void Open(object sender, RoutedEventArgs e)
    {
        Loaded -= Open;
        Focus();
        Start(progress.RetryPosition);
    }

    private void Start(int offset = 0, bool seeking = false)
    {
        if (closed) return;
        Stop(keepPicture: seeking);
        ended = false;
        if (!seeking) paused = false;
        Status.Text = live ? "正在连接直播…" : "正在加载视频…";
        Retry.Visibility = Visibility.Collapsed;
        elapsed = offset;
        if (!seeking) duration = 0;
        RenderState();
        Reveal();
        if (!OnlinePlayerDecoder.Accepts(source)) { StreamFailed("请检查播放地址。"); return; }
        inactivity.Restart();
        timer.Start();
        if (!MediaTools.Available)
        {
            if (!source.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            {
                StreamFailed("此版本只能直接播放 MP4。播放直播流需要包含 FFmpeg 的完整版。");
                return;
            }
            Direct(offset);
            return;
        }
        _ = StreamAsync(offset);
    }

    private void Stop(bool keepPicture = false)
    {
        timer.Stop();
        var pending = request;
        request = null;
        pending?.Cancel();
        if (native is { } element)
        {
            native = null;
            try { element.Close(); } catch (Exception) { /* A failed decoder may already be closed. */ }
        }
        if (!keepPicture || VideoHost.Children.Count == 0 || VideoHost.Children[0] is not Image { Source: not null })
            VideoHost.Children.Clear();
        ready = false;
        Volume.IsEnabled = Mute.IsEnabled = true;
        Mute.Content = volume == 0 ? "取消静音" : "静音";
    }

    internal void Close()
    {
        if (closed) return;
        closed = true;
        Loaded -= Open;
        progress.Checkpoint();
        Stop();
        RestoreWindow();
        Closed?.Invoke();
    }

    private void StreamFailed(string message = "播放中断，请检查连接和片源后重试。")
    {
        progress.Checkpoint();
        Stop();
        duration = elapsed = 0;
        paused = true;
        RenderState();
        Reveal();
        Status.Text = message;
        Retry.Visibility = Visibility.Visible;
        Retry.Content = "重试";
    }

    internal static bool EndedEarly(int position, int length) => length > 0 && position < length - 3;

    private void Complete()
    {
        if (live) { StreamFailed("直播已中断，可以重试连接。"); return; }
        if (EndedEarly(elapsed, duration)) { StreamFailed(); return; }
        progress.Complete(duration);
        if (duration > 0) elapsed = duration;
        Stop(keepPicture: true);
        ended = paused = true;
        RenderState();
        Reveal();
        Status.Text = "播放结束";
    }

    // Bundles without FFmpeg can still play system-supported MP4 URLs.
    private void Direct(int offset)
    {
        try
        {
            var element = new MediaElement
            {
                LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close,
                ScrubbingEnabled = true, Volume = volume / 100.0, Stretch = Stretch.Uniform
            };
            native = element;
            VideoHost.Children.Add(element);
            element.MediaOpened += (_, _) =>
            {
                if (native != element) return;
                if (!element.HasVideo) { StreamFailed(); return; }
                if (offset > 0 && element.NaturalDuration.HasTimeSpan &&
                    offset < element.NaturalDuration.TimeSpan.TotalSeconds)
                {
                    try { element.Position = TimeSpan.FromSeconds(offset); }
                    catch (Exception) { StreamFailed(); return; }
                }
                if (paused)
                {
                    try { element.Pause(); }
                    catch (Exception) { StreamFailed(); return; }
                }
                Ready();
                ReadNative(element);
            };
            element.MediaFailed += (_, _) => { if (native == element) StreamFailed(); };
            element.MediaEnded += (_, _) =>
            {
                if (native != element) return;
                ReadNative(element);
                if (native == element) Complete();
            };
            element.Source = source;
            if (paused) element.Pause();
            else element.Play();
        }
        catch (Exception) { StreamFailed(); }
    }

    private async Task StreamAsync(int offset)
    {
        using var attempt = new CancellationTokenSource();
        request = attempt;
        var token = attempt.Token;
        var url = source;
        var image = VideoHost.Children.OfType<Image>().FirstOrDefault() ?? new Image { Stretch = Stretch.Uniform };
        if (image.Parent == null) VideoHost.Children.Add(image);
        WriteableBitmap? bitmap = null;
        Task painting = Task.CompletedTask;
        try
        {
            var clock = new Progress<int>(position =>
            {
                if (request != attempt || paused || !ready || position <= elapsed) return;
                inactivity.Restart();
                Display(position, duration);
            });
            var end = await Task.Run(() => Stream(url, offset, token, clock, (buffer, width, height, position, length, silent) =>
            {
                // Two alternating buffers let the decoder read ahead during a
                // compositor update. Never queue more than one pending UI copy.
                painting.GetAwaiter().GetResult();
                painting = Dispatcher.InvokeAsync(() =>
                {
                    if (request != attempt) return;
                    bool first = bitmap == null;
                    if (bitmap == null)
                    {
                        image.Source = bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr24, null);
                        Ready();
                    }
                    bitmap.WritePixels(new Int32Rect(0, 0, width, height), buffer, OnlinePlayerDecoder.Stride(width), 0);
                    inactivity.Restart();
                    Status.Text = "";
                    if (silent && Mute.IsEnabled)
                    {
                        Mute.Content = "无音频设备";
                        Volume.IsEnabled = Mute.IsEnabled = false;
                    }
                    if (first || elapsed != position || duration != length) Display(position, length);
                }, DispatcherPriority.Normal, token).Task;
            }), token);
            await painting;
            if (request != attempt) return;
            // The last picture can be held for seconds after its presentation timestamp.
            // Use the decoded endpoint, never the advertised duration, to detect a cutoff.
            Display(end.Position, end.Length);
            Complete();
        }
        catch (Exception) { if (request == attempt) StreamFailed(); }
    }

    // Both clocks begin at zero after each seek. PCM is interleaved about
    // 180 ms ahead of the images. If the connection stalls, rebase at the
    // next packet instead of playing the backlog in a burst.
    private (int Position, int Length) Stream(Uri url, int offset, CancellationToken token, IProgress<int> progress,
        Action<byte[], int, int, int, int, bool> show)
    {
        using var sound = new OnlinePlayerAudio();
        var clock = new Stopwatch();
        long bytes = 0, correction = 0;
        int length = 0, lastSecond = 0;
        bool silent = false, firstFrame = true;
        const int rate = OnlinePlayerDecoder.BytesPerSecond;
        void Pace(long due, bool writing = false)
        {
            clock.Start();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                // A paused seek still needs one decoded picture at the requested time.
                if (paused && !firstFrame)
                {
                    sound.Pause(true);
                    clock.Stop();
                    while (paused) if (token.WaitHandle.WaitOne(20)) token.ThrowIfCancellationRequested();
                    clock.Start();
                    sound.Pause(false);
                }
                long now = clock.ElapsedMilliseconds + correction;
                long delay = due - now;
                if (delay <= 0 && (!writing || sound.Queued < rate / 3))
                {
                    if (delay < -250) correction += delay;
                    return;
                }
                // Only advance while waiting for a known timestamp. A blocked network
                // read never enters this loop and still triggers the inactivity timeout.
                if (delay > 0 && now / 1000 > lastSecond)
                {
                    lastSecond = (int)(now / 1000);
                    progress.Report(offset + lastSecond);
                }
                token.WaitHandle.WaitOne((int)Math.Max(1, Math.Min(12, delay)));
            }
        }
        long videoEnd = OnlinePlayerDecoder.Decode(url, offset, token, seconds => length = live ? 0 : seconds,
            (data, width, height, ms) =>
            {
                Pace(ms);
                firstFrame = false;
                lastSecond = (int)(ms / 1000);
                show(data, width, height, offset + lastSecond, length, silent);
            },
            (data, count) =>
            {
                long ms = bytes * 1000 / rate;
                Pace(ms - 180, true);
                if (!(paused && firstFrame) && !sound.Play(data, count, volume)) silent = true;
                bytes += count;
            });
        long end = Math.Max(videoEnd, bytes * 1000 / rate);
        Pace(end);
        while (sound.Queued > 0)
            if (token.WaitHandle.WaitOne(10)) token.ThrowIfCancellationRequested();
        return (offset + (int)(end / 1000), length);
    }

    private void Ready()
    {
        ready = true;
        inactivity.Restart();
        Status.Text = "";
        RenderState();
        Reveal();
    }

    private void ReadNative(MediaElement player)
    {
        try
        {
            int position = (int)player.Position.TotalSeconds;
            if (position != elapsed) inactivity.Restart();
            Display(position, !live && player.NaturalDuration.HasTimeSpan
                ? (int)player.NaturalDuration.TimeSpan.TotalSeconds : 0);
        }
        catch (Exception) { StreamFailed(); }
    }

    private void CheckProgress()
    {
        if (ready && paused) return;
        if (native is { } player && ready) ReadNative(player);
        if (inactivity.Elapsed.TotalSeconds > 25) { StreamFailed("视频长时间没有响应，请更换片源或重试。"); return; }
        if (!ready) return;
        if (inactivity.Elapsed.TotalSeconds > 2)
        {
            Status.Text = "正在缓冲…";
            Reveal();
            return;
        }
        Status.Text = "";
        if (!hidden && interaction.Elapsed.TotalSeconds >= 3 && !IsSeeking && Mouse.Captured == null)
        {
            hidden = true;
            Controls.IsHitTestVisible = false;
            Controls.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(200)));
        }
    }

    private void Reveal()
    {
        interaction.Restart();
        if (!hidden) return;
        hidden = false;
        Controls.BeginAnimation(OpacityProperty, null);
        Controls.IsHitTestVisible = true;
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        Reveal();
        base.OnPreviewMouseMove(e);
    }

    private void RenderState() => UpdateOnline(elapsed, duration, paused, ready || duration > 0 || ended, ended);

    // Only a decoded frame or the native player's clock confirms a position.
    // Previewing the rail and starting a replacement stream do not update history.
    private void Display(int position, int length)
    {
        duration = Math.Max(0, length);
        elapsed = Math.Max(0, position);
        if (!live && ready) progress.Report(elapsed, duration, paused);
        RenderState();
    }

    private void Seek(int target)
    {
        if (duration <= 0 || live) return;
        Reveal();
        if (native is { } player)
        {
            try
            {
                player.Position = TimeSpan.FromSeconds(target);
                inactivity.Restart();
                if (paused) Display((int)player.Position.TotalSeconds, duration);
            }
            catch (Exception) { StreamFailed(); }
        }
        else Start(target, seeking: true);
    }

    private void VolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        volume = (int)Math.Round(e.NewValue);
        if (volume > 0) restoreVolume = volume;
        Mute.Content = volume == 0 ? "取消静音" : "静音";
        try { if (native != null) native.Volume = volume / 100.0; }
        catch (Exception) { StreamFailed(); }
    }
    private void ToggleMute(object sender, RoutedEventArgs e) => Volume.Value = volume > 0 ? 0 : restoreVolume;

    private void Toggle()
    {
        Reveal();
        if (ended || (live && paused)) { Start(); return; }
        if (!ready && duration <= 0) return;
        paused = !paused;
        try { if (paused) native?.Pause(); else native?.Play(); }
        catch (Exception) { StreamFailed(); return; }
        if (paused) progress.Checkpoint();
        if (ready) Status.Text = "";
        inactivity.Restart();
        RenderState();
    }

    private void Restart(object sender, RoutedEventArgs e)
    {
        Focus();
        Start(progress.RetryPosition);
    }

    private void Fullscreen(object sender, RoutedEventArgs e)
    {
        Reveal();
        if (fullscreen != null) { RestoreWindow(); return; }
        if (Window.GetWindow(this) is not { } window) return;
        fullscreen = window;
        savedState = window.WindowState;
        savedStyle = window.WindowStyle;
        window.WindowState = WindowState.Normal;
        window.WindowStyle = WindowStyle.None;
        window.WindowState = WindowState.Maximized;
        Expand.ToolTip = "退出全屏  F";
        AutomationProperties.SetName(Expand, "退出全屏");
    }

    private void RestoreWindow()
    {
        if (fullscreen is not { } window) return;
        fullscreen = null;
        if (!window.IsLoaded) return;
        window.WindowState = WindowState.Normal;
        window.WindowStyle = savedStyle;
        window.WindowState = savedState;
        Expand.ToolTip = "全屏  F";
        AutomationProperties.SetName(Expand, "全屏");
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Handled || Keyboard.Modifiers != ModifierKeys.None) return;
        Reveal();
        switch (e.Key)
        {
            case Key.Escape when fullscreen != null:
            case Key.F: if (!e.IsRepeat) Fullscreen(this, e); break;
            case Key.Back:
            case Key.Escape: if (!e.IsRepeat) Close(); break;
            case Key.Space when Retry.IsVisible:
            case Key.Enter when Retry.IsVisible: if (!e.IsRepeat) Restart(this, e); break;
            case Key.Left when live: if (!e.IsRepeat) Tune(-1); break;
            case Key.Right when live: if (!e.IsRepeat) Tune(1); break;
            case Key.Up: Volume.Value = Math.Min(100, volume + 5); break;
            case Key.Down: Volume.Value = Math.Max(0, volume - 5); break;
            default: base.OnPreviewKeyDown(e); return;
        }
        e.Handled = true;
    }
}
