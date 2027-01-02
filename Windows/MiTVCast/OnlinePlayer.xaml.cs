using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MiTVCast;

internal partial class OnlinePlayer : Window
{
    private Uri source;
    private readonly OnlineEntry[] channels = Array.Empty<OnlineEntry>();
    internal OnlineEntry? CurrentChannel { get; private set; }
    private readonly bool live;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly Stopwatch inactivity = new();
    private CancellationTokenSource? request;
    private MediaElement? native;
    private volatile bool paused;
    private volatile int volume;
    private int restoreVolume = 65;
    private bool updating, dragging, ended;
    private int duration, elapsed;
    private readonly int initialPosition;
    internal (int elapsed, int duration)? LastPosition { get; private set; }
    private WindowState savedState;

    internal OnlinePlayer(Uri url, string title, bool live, int resume = 0)
    {
        source = url;
        this.live = live;
        initialPosition = live ? 0 : Math.Max(0, resume);
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        volume = (int)Volume.Value;
        Heading.Text = title;
        Category.Text = live ? "电视直播" : "在线影视";
        timer.Tick += (_, _) => CheckProgress();
        Loaded += Open;
        Closed += (_, _) => Stop();
    }

    // Snapshot the currently filtered channels. Playback must not implicitly start
    // a different stream if the originating subscription refreshes underneath it.
    internal OnlinePlayer(OnlineEntry selected, OnlineEntry[] channels) : this(selected.Url, selected.Title, true)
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
        Heading.Text = CurrentChannel.Title;
        if (IsLoaded) Start();
    }

    private void Open(object sender, RoutedEventArgs e)
    {
        Loaded -= Open;
        Start(initialPosition);
    }

    private void Start(int offset = 0)
    {
        Stop();
        ended = paused = false;
        Status.Text = "正在连接…";
        Retry.Visibility = Visibility.Collapsed;
        Display(offset, 0);
        if (!OnlinePlayerDecoder.Accepts(source)) { Failed("请检查播放地址。"); return; }
        inactivity.Restart();
        timer.Start();
        if (!MediaTools.Available)
        {
            if (!source.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            {
                Failed("此版本只能直接播放 MP4。播放直播流需要包含 FFmpeg 的完整版。");
                return;
            }
            Direct(offset);
            return;
        }
        _ = StreamAsync(offset);
    }

    private void Stop()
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
        Screen.Children.Clear();
        Play.IsEnabled = false;
        dragging = false;
        Timeline.Visibility = Visibility.Hidden;
        Volume.IsEnabled = Mute.IsEnabled = true;
        Mute.Content = volume == 0 ? "取消静音" : "静音";
    }

    private void Failed(string message = "播放中断，请检查连接和片源后重试。")
    {
        Stop();
        Display(0, 0);
        Status.Text = message;
        Retry.Visibility = Visibility.Visible;
        Retry.Content = "重试";
    }

    internal static bool EndedEarly(int position, int length) => length > 0 && position < length - 3;

    private void Complete()
    {
        if (live) { Failed("直播已中断，可以重试连接。"); return; }
        if (EndedEarly(elapsed, duration)) { Failed(); return; }
        if (duration > 0) LastPosition = (duration, duration);
        Stop();
        ended = true;
        Status.Text = "播放结束";
        Retry.Visibility = Visibility.Visible;
        Retry.Content = "重新播放";
    }

    // Bundles without FFmpeg can still play system-supported MP4 URLs.
    private void Direct(int offset)
    {
        try
        {
            var element = new MediaElement
            {
                LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close,
                Volume = volume / 100.0, Stretch = Stretch.Uniform
            };
            native = element;
            Screen.Children.Add(element);
            element.MediaOpened += (_, _) =>
            {
                if (native != element) return;
                if (!element.HasVideo) { Failed(); return; }
                if (offset > 0 && element.NaturalDuration.HasTimeSpan &&
                    offset < element.NaturalDuration.TimeSpan.TotalSeconds)
                {
                    try { element.Position = TimeSpan.FromSeconds(offset); }
                    catch (Exception) { Failed(); return; }
                }
                Ready();
            };
            element.MediaFailed += (_, _) => { if (native == element) Failed(); };
            element.MediaEnded += (_, _) => { if (native == element) Complete(); };
            element.Source = source;
            element.Play();
        }
        catch (Exception) { Failed(); }
    }

    private async Task StreamAsync(int offset)
    {
        using var attempt = new CancellationTokenSource();
        request = attempt;
        var token = attempt.Token;
        var image = new Image { Stretch = Stretch.Uniform };
        Screen.Children.Add(image);
        WriteableBitmap? bitmap = null;
        Task painting = Task.CompletedTask;
        try
        {
            var progress = new Progress<int>(position =>
            {
                if (request != attempt || paused || !Play.IsEnabled || position <= elapsed) return;
                inactivity.Restart();
                Display(position, duration);
            });
            var end = await Task.Run(() => Stream(offset, token, progress, (buffer, width, height, position, length, silent) =>
            {
                // Two alternating buffers let the decoder read ahead during a
                // compositor update. Never queue more than one pending UI copy.
                painting.GetAwaiter().GetResult();
                painting = Dispatcher.InvokeAsync(() =>
                {
                    if (request != attempt) return;
                    if (bitmap == null)
                    {
                        image.Source = bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr24, null);
                        Ready();
                    }
                    bitmap.WritePixels(new Int32Rect(0, 0, width, height), buffer, OnlinePlayerDecoder.Stride(width), 0);
                    inactivity.Restart();
                    if (!paused) Status.Text = "";
                    if (silent && Mute.IsEnabled)
                    {
                        Mute.Content = "无音频设备";
                        Volume.IsEnabled = Mute.IsEnabled = false;
                    }
                    if (elapsed != position || duration != length) Display(position, length);
                }, DispatcherPriority.Normal, token).Task;
            }), token);
            await painting;
            if (request != attempt) return;
            // The last picture can be held for seconds after its presentation timestamp.
            // Use the decoded endpoint, never the advertised duration, to detect a cutoff.
            Display(end.Position, end.Length);
            Complete();
        }
        catch (Exception) { if (request == attempt) Failed(); }
    }

    // Both clocks begin at zero after each seek. PCM is interleaved about
    // 180 ms ahead of the images. If the connection stalls, rebase at the
    // next packet instead of playing the backlog in a burst.
    private (int Position, int Length) Stream(int offset, CancellationToken token, IProgress<int> progress,
        Action<byte[], int, int, int, int, bool> show)
    {
        using var sound = new OnlinePlayerAudio();
        var clock = new Stopwatch();
        long bytes = 0, correction = 0;
        int length = 0, lastSecond = 0;
        bool silent = false;
        const int rate = OnlinePlayerDecoder.BytesPerSecond;
        void Pace(long due, bool writing = false)
        {
            clock.Start();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (paused)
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
        long videoEnd = OnlinePlayerDecoder.Decode(source, offset, token, seconds => length = live ? 0 : seconds,
            (data, width, height, ms) =>
            {
                Pace(ms);
                lastSecond = (int)(ms / 1000);
                show(data, width, height, offset + lastSecond, length, silent);
            },
            (data, count) =>
            {
                long ms = bytes * 1000 / rate;
                Pace(ms - 180, true);
                if (!sound.Play(data, count, volume)) silent = true;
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
        Play.IsEnabled = true;
        inactivity.Restart();
        Status.Text = "";
        ShowPlayState();
    }

    private void CheckProgress()
    {
        if (paused) return;
        if (native is { } player && Play.IsEnabled)
        {
            try
            {
                int position = (int)player.Position.TotalSeconds;
                if (position != elapsed) inactivity.Restart();
                Display(position, !live && player.NaturalDuration.HasTimeSpan
                    ? (int)player.NaturalDuration.TimeSpan.TotalSeconds : 0);
            }
            catch (Exception) { Failed(); return; }
        }
        if (inactivity.Elapsed.TotalSeconds > 25) Failed("视频长时间没有响应，请更换片源或重试。");
        else if (Play.IsEnabled) Status.Text = inactivity.Elapsed.TotalSeconds > 2 ? "正在缓冲…" : "";
    }

    private static string Clock(int time) =>
        (time >= 3600 ? $"{time / 3600}:" : "") + $"{time / 60 % 60:00}:{time % 60:00}";

    private void Display(int position, int length)
    {
        duration = Math.Max(0, length);
        elapsed = Math.Max(0, position);
        // Opening, seeking or a network error must not overwrite a known position.
        if (!live && Play.IsEnabled && duration > 0 && elapsed > 0)
            LastPosition = (elapsed, duration);
        if (dragging) return;
        updating = true;
        Length.Text = duration > 0 ? Clock(duration) : "";
        Elapsed.Text = Clock(elapsed);
        Timeline.Maximum = Math.Max(1, duration);
        Timeline.Value = elapsed;
        Timeline.Visibility = duration > 0 ? Visibility.Visible : Visibility.Hidden;
        updating = false;
    }

    private void Seek(int target)
    {
        if (duration <= 0 || live || !Play.IsEnabled) return;
        target = Math.Min(duration - 1, Math.Max(0, target));
        if (native is { } player)
        {
            try { player.Position = TimeSpan.FromSeconds(target); inactivity.Restart(); }
            catch (Exception) { Failed(); }
        }
        else Start(target);
    }

    private void StartDrag(object sender, MouseButtonEventArgs e) => dragging = true;
    private void EndDrag(object sender, MouseButtonEventArgs e)
    {
        if (!dragging) return;
        dragging = false;
        Seek((int)Timeline.Value);
    }
    private void LostDrag(object sender, MouseEventArgs e)
    {
        if (dragging) { dragging = false; Display(elapsed, duration); }
    }
    private void PositionChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (updating) return;
        if (dragging) Elapsed.Text = Clock((int)e.NewValue);
        else Seek((int)e.NewValue);
    }

    private void VolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        volume = (int)Math.Round(e.NewValue);
        if (volume > 0) restoreVolume = volume;
        if (Mute != null) Mute.Content = volume == 0 ? "取消静音" : "静音";
        try { if (native != null) native.Volume = volume / 100.0; }
        catch (Exception) { Failed(); }
    }
    private void ToggleMute(object sender, RoutedEventArgs e) => Volume.Value = volume > 0 ? 0 : restoreVolume;
    private void ShowPlayState()
    {
        PlayGlyph.Data = Geometry.Parse(paused ? "M 2,1 L 17,9 L 2,17 Z" : "M 1,1 H 6 V 17 H 1 Z M 11,1 H 16 V 17 H 11 Z");
        AutomationProperties.SetName(Play, paused ? "播放" : "暂停");
    }
    private void Toggle(object sender, RoutedEventArgs e)
    {
        if (ended) { Start(); return; }
        if (!Play.IsEnabled) return;
        paused = !paused;
        try { if (paused) native?.Pause(); else native?.Play(); }
        catch (Exception) { Failed(); return; }
        Status.Text = paused ? "已暂停" : "";
        inactivity.Restart();
        ShowPlayState();
    }

    private void Restart(object sender, RoutedEventArgs e) => Start();
    private void Exit(object sender, RoutedEventArgs e) => Close();
    private void Fullscreen(object sender, RoutedEventArgs e)
    {
        if (WindowStyle == WindowStyle.None)
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = savedState;
            Expand.ToolTip = "全屏  F";
        }
        else
        {
            savedState = WindowState;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
            Expand.ToolTip = "退出全屏  F";
        }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || Keyboard.Modifiers != ModifierKeys.None) return;
        switch (e.Key)
        {
            case Key.Escape when WindowStyle == WindowStyle.None:
            case Key.F: if (!e.IsRepeat) Fullscreen(this, e); break;
            case Key.Back:
            case Key.Escape: if (!e.IsRepeat) Close(); break;
            case Key.Space when !Retry.IsKeyboardFocused: if (!e.IsRepeat) Toggle(this, e); break;
            case Key.Left when live: if (!e.IsRepeat) Tune(-1); break;
            case Key.Right when live: if (!e.IsRepeat) Tune(1); break;
            case Key.Left: Seek(elapsed - 10); break;
            case Key.Right: Seek(elapsed + 10); break;
            case Key.Up: Volume.Value = Math.Min(100, volume + 5); break;
            case Key.Down: Volume.Value = Math.Max(0, volume - 5); break;
            default: return;
        }
        e.Handled = true;
    }
}
