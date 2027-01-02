using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace MiTVCast;

public partial class PlaybackSurface : UserControl
{
    internal event Action? Back;
    internal event Action? StopRequested;
    internal event Action? ToggleRequested;
    internal event Action<int>? SeekRequested;
    internal event Action<string>? Failed;

    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer opening = new() { Interval = TimeSpan.FromSeconds(25) };
    private MediaElement? video;
    private Uri? original;
    private CancellationTokenSource? pending;
    private string? temporary;
    private bool remuxed;
    private SubtitleTrack? subtitles;
    private bool subtitlesEnabled;
    private TimeSpan subtitlePosition;
    private bool remote, online, paused, ended, scrubbing, updating;
    private int elapsed, duration;

    public PlaybackSurface()
    {
        InitializeComponent();
        timer.Tick += (_, _) => ReadPosition(tick: true);
        opening.Tick += (_, _) =>
        {
            if (video != null) CannotPlay(video);
            else opening.Stop();
        };
        Loaded += (_, _) => FocusPlayer();
        IsVisibleChanged += (_, _) => FocusPlayer();
        SizeChanged += (_, _) => SubtitleText.FontSize = Math.Max(20, Math.Min(38, ActualWidth / 40));
        Unloaded += (_, _) => Reset();
        Reset();
    }

    private void FocusPlayer()
    {
        if (Window.GetWindow(this)?.IsActive == true && IsVisible && (remote || online || original != null) && !IsKeyboardFocusWithin) Focus();
    }

    internal void ShowRemote(string title, string computer, string destination, ImageSource? image)
    {
        Reset();
        remote = true;
        Present(title, computer, destination, "TV");
        Cover.Source = image;
        NoCover.Visibility = image == null ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void UpdateRemote(int elapsed, int duration, bool paused, bool canControl)
    {
        if (!remote) return;
        EndButton.IsEnabled = canControl;
        Render(elapsed, duration, paused, canControl);
    }

    // The online decoder owns its frames and clock. Reuse the library's controls,
    // including mouse capture, preview, keyboard seeking and cancellation.
    internal bool IsSeeking => scrubbing;

    internal void ShowOnline(string title, string source, bool live)
    {
        online = true;
        Present(title, source, "这台电脑", "Screen");
        EndButton.IsEnabled = true;
        OnlineTools.Visibility = Status.Visibility = Visibility.Visible;
        LiveBadge.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        Elapsed.Visibility = Timeline.Visibility = DurationLabel.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void UpdateOnline(int seconds, int total, bool isPaused, bool ready, bool finished)
    {
        ended = finished;
        LiveState.Text = isPaused && ready ? "已暂停" : "直播";
        Render(seconds, total, isPaused, ready);
    }

    // The controller owns the selected file pin or trusted HTTP lease for this session.
    internal void PlayLocal(Uri source, string title, string computer)
    {
        Reset();
        if (!CompatibilityVideo.ValidSource(source))
        {
            Fail("无法打开这个视频地址，请返回片库重新选择。");
            return;
        }
        original = source;
        Present(title, computer, "这台电脑", "Screen");
        EndButton.IsEnabled = true;
        if (CompatibilityVideo.PreferFast(source)) _ = PrepareAsync(source, fast: true);
        else Open(source);
    }

    private void Present(string title, string computer, string destination, string icon)
    {
        MovieTitle.Text = title;
        Origin.Text = "来自 " + computer;
        Destination.Text = "在" + destination + "上播放";
        DestinationIcon.Data = (Geometry)Resources[icon];
        FocusPlayer();
    }

    private void Open(Uri source)
    {
        Notice("正在打开视频…");
        // Each source has its own event sender. Late codec callbacks cannot affect its replacement.
        MediaElement? player = null;
        try
        {
            player = new MediaElement
            {
                LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close,
                ScrubbingEnabled = true, Stretch = Stretch.Uniform, Volume = 1
            };
            video = player;
            VideoHost.Children.Add(player);
            player.MediaOpened += Opened;
            player.MediaEnded += Ended;
            player.MediaFailed += PlaybackFailed;
            opening.Start();
            player.Source = source;
            if (video == player) player.Play();
        }
        catch (Exception)
        {
            if (player == null) Fail("无法启动 Windows 播放器，请检查系统的媒体功能。");
            else CannotPlay(player);
        }
    }

    private void Opened(object sender, RoutedEventArgs e)
    {
        if (video == null || sender != video) return;
        opening.Stop();
        if (!video.HasVideo) { CannotPlay(video); return; }
        Notice(null);
        paused = ended = false;
        ReadPosition();
        if (video == null || sender != video) return;
        timer.Start();
        if (temporary == null && original != null && pending == null) _ = LoadSubtitlesAsync(original);
    }

    // Direct playback should start even if no text track can be read. Prepared files already
    // obtained their track from the original source, before changing the container to MP4.
    private async Task LoadSubtitlesAsync(Uri source)
    {
        using var request = new CancellationTokenSource();
        pending = request;
        SubtitleTrack? track = null;
        try { track = await EmbeddedSubtitles.LoadAsync(source, request.Token); }
        catch (Exception) { /* A missing or unreadable track must not stop video playback. */ }
        if (pending != request) return;
        pending = null;
        SetSubtitles(track);
    }

    private void SetSubtitles(SubtitleTrack? track)
    {
        subtitles = track;
        SubtitleButton.Visibility = track == null ? Visibility.Collapsed : Visibility.Visible;
        EnableSubtitles(track != null);
    }

    private void ToggleSubtitles(object sender, RoutedEventArgs e)
    {
        if (subtitles != null) EnableSubtitles(!subtitlesEnabled);
    }

    private void EnableSubtitles(bool enabled)
    {
        subtitlesEnabled = enabled;
        SubtitleButton.Content = enabled ? "字幕 开" : "字幕 关";
        string action = enabled ? "关闭字幕" : "开启字幕";
        SubtitleButton.ToolTip = action;
        AutomationProperties.SetName(SubtitleButton, action);
        timer.Interval = TimeSpan.FromMilliseconds(enabled ? 80 : 250);
        ShowSubtitle(subtitlePosition);
    }

    private void ShowSubtitle(TimeSpan position)
    {
        subtitlePosition = position;
        string text = subtitlesEnabled && !ended && video != null && subtitles != null ? subtitles.TextAt(position) : "";
        if (SubtitleText.Text == text) return;
        SubtitleText.Text = text;
        SubtitlePanel.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ReadPosition(bool tick = false)
    {
        if (video is not { } player) return;
        try
        {
            var length = player.NaturalDuration;
            int total = length.HasTimeSpan ? (int)Math.Min(int.MaxValue, Math.Ceiling(length.TimeSpan.TotalSeconds)) : 0;
            var position = player.Position;
            ShowSubtitle(position);
            // Subtitle transitions need fractions of a second. The controls only display whole seconds.
            int seconds = (int)Math.Min(int.MaxValue, position.TotalSeconds);
            if (!tick || elapsed != seconds || duration != total) Render(seconds, total, paused, true);
            bool buffering = player.IsBuffering;
            if (buffering != (Status.Visibility == Visibility.Visible)) Notice(buffering ? "正在缓冲…" : null);
        }
        catch (Exception) { CannotPlay(player); }
    }

    private void Ended(object sender, RoutedEventArgs e)
    {
        if (video == null || sender != video) return;
        timer.Stop();
        Notice(null);
        ended = true;
        ShowSubtitle(TimeSpan.Zero);
        Render(duration > 0 ? duration : elapsed, duration, true, true);
    }

    private void PlaybackFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (sender is MediaElement player) CannotPlay(player);
    }

    private void CannotPlay(MediaElement player)
    {
        if (video != player) return;
        CloseVideo();
        Render(0, 0, true, false);
        if (remuxed && original != null)
        {
            RemoveTemporary();
            Open(original);
            return;
        }
        if (temporary != null || original == null || !CompatibilityVideo.Supported(original))
        {
            Fail("Windows 无法解码此视频。请检查片源或连接，或改用 H.264 视频和 AAC 音频的 MP4 文件。");
            return;
        }
        Notice("Windows 无法直接播放此视频。可先在本机转换，完成后再播放。"
            + (original.IsFile ? "" : "这会通过局域网读取完整视频。")
            + "临时文件最多约 2 GB，返回时删除。");
        ConvertButton.Visibility = Visibility.Visible;
        if (IsVisible) ConvertButton.Focus();
    }

    private void ConvertVideo(object sender, RoutedEventArgs e)
    {
        if (original == null || pending != null || ConvertButton.Visibility != Visibility.Visible) return;
        ConvertButton.Visibility = Visibility.Collapsed;
        Focus();
        _ = PrepareAsync(original, fast: false);
    }

    private async Task PrepareAsync(Uri source, bool fast)
    {
        using var attempt = new CancellationTokenSource();
        pending = attempt;
        Notice(fast ? "正在准备音轨和字幕，返回可取消…" : "正在准备兼容播放，返回可取消…");
        var progress = new Progress<int>(seconds =>
        {
            if (pending == attempt) Notice($"已处理至 {Clock(seconds)}，返回可取消。");
        });
        (string path, SubtitleTrack? subtitles)? result = null;
        try
        {
            result = fast
                ? await CompatibilityVideo.TryPrepareFastAsync(source, progress, attempt.Token)
                : await CompatibilityVideo.PrepareWithSubtitlesAsync(source, progress, attempt.Token);
        }
        catch (Exception) { /* A failed remux can still be playable with installed system codecs. */ }
        if (pending != attempt)
        {
            CompatibilityVideo.Remove(result?.path);
            return;
        }
        pending = null;
        if (result is { } prepared)
        {
            temporary = prepared.path;
            remuxed = fast;
            SetSubtitles(prepared.subtitles);
            Open(new Uri(prepared.path));
        }
        else if (fast) Open(source);
        else Fail("兼容播放准备失败。请检查连接和本机剩余空间。过长的视频或无法顺序读取的共享文件，请改用本地 MP4。");
    }

    private void Notice(string? message)
    {
        Status.Text = message;
        Status.Visibility = message == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Fail(string message)
    {
        Reset();
        Notice(message);
        Failed?.Invoke(message);
    }

    private void CloseVideo()
    {
        opening.Stop();
        timer.Stop();
        var request = pending;
        pending = null;
        request?.Cancel();
        subtitlePosition = TimeSpan.Zero;
        SetSubtitles(null);
        if (video is not { } player) return;
        video = null;
        player.MediaOpened -= Opened;
        player.MediaEnded -= Ended;
        player.MediaFailed -= PlaybackFailed;
        try { player.Close(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // A failed native decoder may already be closed.
        }
        finally { VideoHost.Children.Clear(); }
    }

    private void RemoveTemporary()
    {
        CompatibilityVideo.Remove(temporary);
        temporary = null;
        remuxed = false;
    }

    internal void Reset()
    {
        remote = online = ended = false;
        LiveBadge.Visibility = Tuning.Visibility = OnlineTools.Visibility = Retry.Visibility = Visibility.Collapsed;
        Elapsed.Visibility = Timeline.Visibility = DurationLabel.Visibility = Visibility.Visible;
        original = null;
        CloseVideo();
        RemoveTemporary();
        Cover.Source = null;
        NoCover.Visibility = ConvertButton.Visibility = Visibility.Collapsed;
        MovieTitle.Text = Origin.Text = Destination.Text = "";
        Notice(null);
        EndButton.IsEnabled = false;
        Render(0, 0, true, false);
    }

    private void GoBack(object sender, RoutedEventArgs e)
    {
        // Returning to the library leaves the TV playing and the controls resumable.
        if (remote || online)
        {
            ReleaseSeek();
            SetPosition(elapsed);
        }
        else Reset();
        Back?.Invoke();
    }

    private void EndPlayback(object sender, RoutedEventArgs e)
    {
        if (!EndButton.IsEnabled) return;
        if (remote || online) StopRequested?.Invoke();
        else GoBack(sender, e);
    }

    private void TogglePlayback(object sender, RoutedEventArgs e)
    {
        if (!ToggleButton.IsEnabled) return;
        if (remote || online) { ToggleRequested?.Invoke(); return; }
        if (video is not { } player) return;
        try
        {
            if (paused)
            {
                if (ended) player.Position = TimeSpan.Zero;
                ended = false;
                player.Play();
                timer.Start();
            }
            else
            {
                player.Pause();
                timer.Stop();
            }
            paused = !paused;
            ReadPosition();
        }
        catch (Exception) { CannotPlay(player); }
    }

    private void Render(int position, int total, bool isPaused, bool canControl)
    {
        if (duration != total || !canControl) ReleaseSeek();
        duration = Math.Max(0, total);
        elapsed = Math.Max(0, duration > 0 ? Math.Min(position, duration) : position);
        paused = isPaused;
        ToggleButton.IsEnabled = canControl;
        ToggleIcon.Data = (Geometry)Resources[paused ? "PlayGlyph" : "PauseGlyph"];
        string action = ended ? "重新播放" : paused ? "播放" : "暂停";
        AutomationProperties.SetName(ToggleButton, action);
        ToggleButton.ToolTip = action + "  空格";
        Timeline.IsEnabled = canControl && duration > 0;
        DurationLabel.Text = duration > 0 ? Clock(duration) : "--:--";
        if (!scrubbing) SetPosition(elapsed);
    }

    private static string Clock(int t) => (t >= 3600 ? $"{t / 3600}:" : "") + $"{t / 60 % 60:00}:{t % 60:00}";

    private void SetPosition(int seconds)
    {
        updating = true;
        Timeline.Maximum = Math.Max(1, duration);
        Timeline.Value = duration > 0 ? seconds : 0;
        Elapsed.Text = Clock(seconds);
        updating = false;
    }

    private void Seek(int seconds)
    {
        if (!Timeline.IsEnabled || duration == 0) return;
        int target = Math.Max(0, Math.Min(seconds, duration - 1));
        SetPosition(target);
        if (remote || online) { SeekRequested?.Invoke(target); return; }
        if (video is not { } player) return;
        try
        {
            if (ended) player.Pause();
            ended = false;
            player.Position = TimeSpan.FromSeconds(target);
            ShowSubtitle(TimeSpan.FromSeconds(target));
            Render(target, duration, paused, true);
        }
        catch (Exception) { CannotPlay(player); }
    }

    private void PositionChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!updating && !scrubbing && duration > 0) Seek((int)Math.Round(e.NewValue));
    }

    // Both the thumb and the rail preview locally. Only pointer release sends a seek to the TV.
    private void StartSeek(object sender, MouseButtonEventArgs e)
    {
        if (!Timeline.IsEnabled) return;
        e.Handled = true;
        Timeline.Focus();
        scrubbing = Timeline.CaptureMouse();
        PreviewSeek(sender, e);
    }

    private void PreviewSeek(object sender, MouseEventArgs e)
    {
        if (!scrubbing) return;
        double fraction = (e.GetPosition(Timeline).X - 6.5) / Math.Max(1, Timeline.ActualWidth - 13);
        SetPosition((int)Math.Round(duration * Math.Max(0, Math.Min(1, fraction))));
    }

    private void EndSeek(object sender, MouseButtonEventArgs e)
    {
        if (!scrubbing) return;
        e.Handled = true;
        PreviewSeek(sender, e);
        int seconds = (int)Timeline.Value;
        ReleaseSeek();
        Seek(seconds);
    }

    private void ReleaseSeek()
    {
        scrubbing = false;
        if (Timeline.IsMouseCaptured) Timeline.ReleaseMouseCapture();
    }

    private void CancelSeek(object sender, MouseEventArgs e)
    {
        if (!scrubbing) return;
        scrubbing = false;
        SetPosition(elapsed);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || Keyboard.Modifiers != ModifierKeys.None) return;
        switch (e.Key)
        {
            case Key.Escape:
            case Key.Back:
                if (!e.IsRepeat) GoBack(this, e);
                break;
            case Key.Space:
                if (ConvertButton.IsKeyboardFocused || SubtitleButton.IsKeyboardFocused) return;
                if (!e.IsRepeat) TogglePlayback(this, e);
                break;
            case Key.Home: Seek(0); break;
            case Key.End: Seek(duration); break;
            case Key.Left:
            case Key.Up: Seek((int)Timeline.Value - 10); break;
            case Key.Right:
            case Key.Down: Seek((int)Math.Min(int.MaxValue, Timeline.Value + 10)); break;
            default: return;
        }
        e.Handled = true;
    }
}
