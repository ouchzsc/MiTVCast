using Microsoft.Win32;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MiTVCast;

public partial class MainWindow : Window
{
    private static string VersionNumber { get; } = typeof(MainWindow).Assembly.GetName().Version.ToString(3);
    internal static string VersionLabel => "v" + VersionNumber;

    private readonly Func<CancellationToken, Task<Renderer[]>> discover;
    private readonly string localDeviceName;
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer refreshTimer = new();
    private CancellationTokenSource? inspecting;
    private Renderer[] devices = Array.Empty<Renderer>();
    private Renderer? preferred;
    private bool pinnedService;
    private string? manualAddress;
    private Renderer[] discovered = Array.Empty<Renderer>();
    private LibraryVideo? libraryMovie;
    internal FolderShare Sharing { get; }
    private Playback? playback;
    private string? movie;
    private long size;
    private Preview preview = new();
    private bool firstSearch = true, searching, updating, busy, dragging;
    private string? note;
    private Renderer? Target => Services.SelectedItem as Renderer;

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    public MainWindow() : this(Discovery.SearchAllAsync, Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MiTVCast", "share.json"))
    {
        var args = Environment.GetCommandLineArgs().Skip(1).ToArray();
        if (StartupIntro.Eligible(args, SystemParameters.ClientAreaAnimation, SystemParameters.HighContrast,
                System.Windows.Forms.SystemInformation.TerminalServerSession))
        {
            Intro.Prepare();
            Deactivated += (_, _) => Intro.Finish();
            StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) Intro.Finish(); };
        }
        if (args.Contains("--background")) ShowActivated = false;
        ConfigurePeers(args);
    }

    internal MainWindow(Func<CancellationToken, Task<Renderer[]>> discover, string settings, string? deviceName = null)
    {
        localDeviceName = deviceName ?? LocalDeviceName.Current;
        this.discover = discover;
        Sharing = new FolderShare(settings, PlayFromLibraryAsync, localDeviceName);
        Sharing.Changed += () =>
        {
            if (playback == null && !lifetime.IsCancellationRequested) UpdateDevices();
            Render();
        };
        InitializeComponent();
        string directory = Path.GetDirectoryName(Path.GetFullPath(settings))!;
        Channels.Configure(directory, () => GoHome(Channels, new RoutedEventArgs()));
        OnlineBar.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding("IsEnabled") { Source = Channels.PageContent });
        ConfigureVodShare(directory);
        Channels.CastRequested += ChooseOnlineTV;
        BindLibraryPages();
        VersionText.Text = VersionLabel;
        var icon = BitmapFrame.Create(new Uri("pack://application:,,,/MiTVCast;component/MiTVCast.ico"));
        Icon = icon;
        RefreshDevices();
        refreshTimer.Tick += Refresh;
        Render();
    }

    private async void WindowLoaded(object sender, RoutedEventArgs e)
    {
        int dark = 1;
        DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, sizeof(int));
        await RefreshAsync();
        if (lifetime.IsCancellationRequested) return;
        SetLibraryPaused(peers?.Enabled == false);
    }

    private void WindowClosed(object? sender, EventArgs e)
    {
        Intro.Finish();
        lifetime.Cancel();
        CancelOnlineDialog();
        DisconnectOnline();
        Channels.Share?.Dispose();
        Channels.Leave();
        CloseLibraryPages();
        DisposePeers();
        Sharing.Dispose();
        inspecting?.Cancel();
        refreshTimer.Stop();
        playback?.Dispose();
        playback = null;
        SetThreadExecutionState(0x80000000);
    }

    private async void Refresh(object? sender, EventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        if (searching || playback != null || lifetime.IsCancellationRequested) return;
        searching = true;
        UpdateVodShare();
        refreshTimer.Stop();
        SearchState.Text = "正在搜索电视…";
        SearchMessage.Text = "请确认电视已开机，并与电脑连接同一局域网。";
        Render();
        try
        {
            var found = await discover(lifetime.Token);
            if (lifetime.IsCancellationRequested || playback != null) return;
            discovered = found;
            UpdateDevices();
            SearchState.Text = "未发现电视";
            SearchMessage.Text = "请在电视上打开 MiTVCast 或开启 DLNA。可点「＋」输入接收地址，或按 Ctrl+R 重新搜索。";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (playback == null)
            {
                discovered = Array.Empty<Renderer>();
                UpdateDevices();
                SearchState.Text = "搜索失败";
                SearchMessage.Text = ex.Message;
            }
        }
        finally
        {
            firstSearch = false;
            searching = false;
            if (!lifetime.IsCancellationRequested)
            {
                UpdateVodShare();
                refreshTimer.Interval = TimeSpan.FromSeconds(10);
                refreshTimer.Start();
                Render();
                onlineSearchDone?.Invoke();
            }
        }
    }

    private void UpdateDevices(Renderer? forced = null)
    {
        var combined = discovered.ToList();
        if (manualAddress != null)
        {
            try { combined.Add(ReceiverBrowser.Manual(manualAddress)); }
            catch (IOException) { } // A manual address can be off-subnet after switching Wi-Fi.
        }
        Sharing.Update(combined);
        // A verified, open library connection is stronger evidence than a missed mDNS reply.
        if (Sharing.ConnectedReceiver is Renderer connected) combined.Insert(0, connected);
        if (forced != null) combined.Insert(0, forced);
        devices = Renderer.Ordered(combined);
        UpdateVodShare();
        updating = true;
        var selected = forced == null ? Renderer.Preferred(devices, preferred, pinnedService) :
            devices.First(r => r.Control == forced.Control);
        var rows = devices.GroupBy(r => r.IP).Select(g => g.FirstOrDefault(d => d.Rank == 0) ?? g.First()).ToList();
        TVs.ItemsSource = rows;
        TVs.SelectedItem = rows.FirstOrDefault(r => r.IP == selected?.IP);
        ShowServices(selected);
        updating = false;
        RefreshDevices();
    }

    private void ShowServices(Renderer? renderer)
    {
        Services.ItemsSource = devices.Where(d => d.IP == renderer?.IP).ToList();
        Services.SelectedItem = renderer;
        if (renderer != null) preferred = renderer;
    }

    private void TVChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updating) return;
        updating = true;
        pinnedService = false;
        ShowServices(devices.FirstOrDefault(d => d.IP == (TVs.SelectedItem as Renderer)?.IP));
        updating = false;
        Message(null);
        Render();
    }

    private void ServiceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updating) return;
        if (Target != null) { preferred = Target; pinnedService = true; }
        Message(null);
        Render();
    }

    private async void Choose(object sender, RoutedEventArgs e)
    {
        if (playback != null) return;
        var picker = new OpenFileDialog
        {
            Title = "选择要投到电视上的视频",
            Filter = "本地视频|" + string.Join(";", VideoServer.Formats.Keys.Select(ext => "*" + ext))
        };
        if (picker.ShowDialog(this) == true) await LoadAsync(picker.FileName);
    }

    private void DragFiles(object sender, DragEventArgs e)
    {
        bool valid = !Intro.IsVisible && !OverlayVisible && !Viewer.IsVisible && !startingMovie && playback == null && e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = valid ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void DropFiles(object sender, DragEventArgs e)
    {
        if (Intro.IsVisible || OverlayVisible || Viewer.IsVisible || startingMovie || playback != null) return;
        OpenCast(sender, e);
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length == 1)
            await LoadAsync(files[0]);
        else Message("请一次拖入一个本地视频文件。");
    }

    private void Clear(object sender, RoutedEventArgs e)
    {
        if (playback != null) return;
        inspecting?.Cancel();
        inspecting = null;
        libraryMovie = null;
        movie = note = null;
        preview = new Preview();
        Audio.IsChecked = false;
        Message(null);
        Render();
    }

    internal async Task LoadAsync(string path, LibraryVideo? selection = null)
    {
        if (selection == null) ShowPage(CastPage);
        if (playback != null) { Message("请先停止当前投屏，再更换视频。"); return; }
        try
        {
            using var source = VideoServer.Open(path);
            selection?.Validate(source);
            size = source.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Message(ex.Message);
            return;
        }
        Clear(this, new RoutedEventArgs());
        libraryMovie = selection;
        movie = path;
        using var cancel = new CancellationTokenSource();
        inspecting = cancel;
        Render();
        var info = await Task.Run(() => MediaTools.Inspect(path, cancel.Token));
        if (cancel.IsCancellationRequested || inspecting != cancel || libraryMovie != selection) return;
        inspecting = null;
        preview = info;
        Audio.IsChecked = preview.Recommended;
        Render();
    }

    private void AudioChanged(object sender, RoutedEventArgs e) => Render();

    private async void Cast(object sender, RoutedEventArgs e)
    {
        if (CastButton.IsEnabled && Target != null)
        {
            libraryMovie = null;
            await BeginAsync(Target);
        }
    }

    private async Task BeginAsync(Renderer target)
    {
        if (movie == null || playback != null || busy) return;
        if (libraryMovie == null && !Viewer.IsVisible && !OverlayVisible) ShowPage(CastPage);
        busy = true;
        note = null;
        Message(null);
        Playback? current = null;
        try
        {
            current = new Playback(target, movie, preview.Duration, Audio.IsChecked == true ? 0 : null, libraryMovie,
                (source, seconds) => source == playback && !dragging
                    ? ControlAsync(p => p.SeekAsync(seconds)) : Task.CompletedTask);
            playback = current;
            Render();
            await current.StartAsync();
            if (current != playback) return;
            SetThreadExecutionState(0x80000001); // ES_CONTINUOUS | ES_SYSTEM_REQUIRED
            busy = false;
            Render();
            _ = MonitorAsync(current);
        }
        catch (Exception ex)
        {
            if (lifetime.IsCancellationRequested || current != playback) return;
            Finish(null, ex.Message);
        }
    }

    private async Task MonitorAsync(Playback current)
    {
        while (current == playback)
        {
            if (!busy)
            {
                try { await current.PollAsync(); }
                catch (Exception ex)
                {
                    if (current == playback) Finish(null, ex.Message);
                    return;
                }
                if (current != playback) return;
                switch (current.State)
                {
                    case PlaybackState.Finished: Finish("投屏已结束"); return;
                    case PlaybackState.Replaced: Finish("电视已切换内容"); return;
                    case PlaybackState.NoData: Finish(null, "电视没有读取视频，请检查 Windows 防火墙或更换接收服务。"); return;
                    case PlaybackState.Disconnected: Finish(null, "电视连接已断开，请重新搜索。"); return;
                    case PlaybackState.Failed: Finish(null, "音频转换失败，请关闭「音频兼容」后重试。"); return;
                }
                Render();
            }
            await Task.Delay(900);
        }
    }

    private void Finish(string? message, string? error = null)
    {
        playback?.Dispose();
        playback = null;
        SetThreadExecutionState(0x80000000);
        busy = dragging = false;
        note = message;
        Message(error);
        UpdateDevices();
        Render();
    }

    private async Task ControlAsync(Func<Playback, Task> action, bool stop = false)
    {
        var current = playback;
        if (current == null || busy) return;
        busy = true;
        Message(null);
        Render();
        try
        {
            await action(current);
            if (stop && current == playback) Finish("已停止投屏");
        }
        catch (Exception ex)
        {
            if (current != playback) return;
            if (stop) Finish(null, "已关闭本地视频服务。电视未确认停止，可能仍在播放缓存内容。");
            else if (current.State == PlaybackState.Loading) Finish(null, ex.Message);
            else Message(ex.Message);
        }
        finally
        {
            if (current == playback) { busy = false; Render(); }
        }
    }

    private async void Stop(object sender, RoutedEventArgs e) => await ControlAsync(p => p.StopAsync(), true);
    private async void Toggle(object sender, RoutedEventArgs e) => await ControlAsync(p => p.ToggleAsync());
    private void SeekStarted(object sender, MouseButtonEventArgs e) => dragging = true;

    private void PositionChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (dragging && playback != null)
            Time.Text = Clock((int)e.NewValue) + " / " + Clock(playback.Duration);
    }

    private async void SeekEnded(object sender, MouseButtonEventArgs e)
    {
        if (dragging) await SeekAsync();
    }

    private async void SeekKey(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right or Key.Home or Key.End) await SeekAsync();
    }

    internal async Task SeekAsync()
    {
        dragging = false;
        if (playback == null || !Timeline.IsEnabled) return;
        int target = Math.Min((int)Timeline.Value, Math.Max(0, playback.Duration - 1));
        await ControlAsync(p => p.SeekAsync(target));
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (Intro.IsVisible)
        {
            Intro.Finish();
            e.Handled = e.SystemKey != Key.F4;
            return;
        }
        if (OverlayVisible)
        {
            if (e.Key != Key.Escape) return;
            if (DialogShade.IsVisible) CloseDialog();
            else LocalSettings.Back();
            e.Handled = true;
            return;
        }
        if (Viewer.IsVisible || startingMovie) return;
        if (Channels.IsVisible)
        {
            if (e.Key == Key.Escape) Channels.Back();
            else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.R) Channels.Refresh();
            else return;
            e.Handled = true;
            return;
        }
        if (Shelf.IsVisible)
        {
            if (e.Key == Key.Escape) ShelfBack();
            else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.R) LoadShelf();
            else return;
            e.Handled = true;
            return;
        }
        if (Services.IsDropDownOpen || AddressPopup.IsOpen || SharePopup.IsOpen) return;
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.O) Choose(this, e);
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.R) RefreshHome(this, e);
        else if (e.Key == Key.Escape && !HomePage.IsVisible) GoHome(this, e);
        else if (!CastPage.IsVisible || e.OriginalSource is Button) return;
        else if (e.Key == Key.Return && CastButton.IsEnabled) Cast(this, e);
        else if (e.Key == Key.Space && playback != null && PauseButton.IsEnabled) Toggle(this, e);
        else return;
        e.Handled = true;
    }

    private void Message(string? text)
    {
        Warning.Text = text;
        Warning.Visibility = Show(!string.IsNullOrEmpty(text));
        HomeNotice.Text = text;
        HomeNotice.Visibility = Warning.Visibility;
    }

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    private static string Clock(int t) => (t >= 3600 ? $"{t / 3600}:" : "") + $"{t / 60 % 60:00}:{t % 60:00}";
    private static string FileSize(long n) => n >= 1073741824 ? $"{n / 1073741824.0:F2} GB" :
        n >= 1048576 ? $"{n / 1048576.0:F1} MB" : $"{Math.Max(1, n / 1024)} KB";

    private void Render()
    {
        bool active = playback != null;
        bool ready = playback?.State is PlaybackState.Playing or PlaybackState.Paused;
        bool paused = playback?.State == PlaybackState.Paused;
        bool live = Audio.IsChecked == true;

        RenderSharing();
        RenderHomeState();
        AddTVButton.IsEnabled = !active;
        TVs.IsEnabled = Services.IsEnabled = Audio.IsEnabled = !active;
        RefreshButton.IsEnabled = !active && !searching;
        SearchHint.Visibility = Show(devices.Length == 0);
        ServicePanel.Visibility = Show(Target != null);
        AudioPanel.Visibility = Show(preview.Compatible);
        AudioLabel.Text = preview.Codec + (live ? " → AAC 双声道 · 实时" : " · 原片直传");

        EmptyStage.Visibility = Show(movie == null);
        MovieStage.Visibility = Show(movie != null);
        Poster.Source = preview.Image;
        Film.Visibility = Show(preview.Image == null);
        Replace.Visibility = Show(!active);
        Badge.Visibility = Show(active);
        Outline.Opacity = movie != null ? 0.35 : 1;

        CastButton.Visibility = Privacy.Visibility = Details.Visibility = Show(!active);
        CastButton.IsEnabled = !active && !busy && Target != null && movie != null && inspecting == null;
        PauseButton.Visibility = StopButton.Visibility = Timeline.Visibility = Time.Visibility = Show(active);
        PauseButton.IsEnabled = ready && !busy;
        StopButton.IsEnabled = !busy;
        PauseButton.Content = paused ? "\uE768" : "\uE769";
        PauseButton.ToolTip = paused ? "继续播放  空格" : "暂停播放  空格";
        FileTitle.Text = movie == null ? "局域网直传" : Path.GetFileName(movie);
        FileTitle.ToolTip = movie;

        if (playback == null)
        {
            Details.Text = movie == null ? "仅所选电视可读取视频，无需上传云端" :
                string.Join("   ·   ", new[] { note, Path.GetExtension(movie).TrimStart('.').ToUpperInvariant(),
                    FileSize(size), preview.Duration > 0 ? Clock(preview.Duration) : null,
                    inspecting != null ? "正在读取视频…" : null,
                    Target == null && devices.Length > 0 ? "请选择电视" : null }.Where(s => s != null));
            return;
        }

        Status.Text = paused ? "已暂停" : ready ? "正在播放" : playback.Bytes > 0 ? "正在缓冲" : "正在连接电视";
        Timeline.IsEnabled = ready && !busy && playback.Duration > 0;
        if (!dragging)
        {
            Timeline.Maximum = Math.Max(1, playback.Duration);
            Timeline.Value = playback.Elapsed;
            Time.Text = (playback.Estimated ? "约 " : "") + Clock(playback.Elapsed) + " / " +
                (playback.Duration > 0 ? Clock(playback.Duration) : "--:--");
        }
    }

    private void Help(object sender, RoutedEventArgs e) => MessageBox.Show(this,
        "连接电视\r\n在电视上打开 MiTVCast，按 Ctrl+R 搜索或点「＋」输入接收地址。也可使用自带的 DLNA。仅在受信任的局域网中使用。\r\n\r\n" +
        "用遥控器选片\r\n选中运行 MiTVCast 的电视，点「共享目录」。在电视上用上下键选择，左右键翻页，确认键播放。点顶部的目录名可停止共享。\r\n\r\n" +
        "无法播放\r\n请在受信任的专用网络上允许 MiTVCast 通过 Windows 防火墙，或切换接收服务。推荐 H.264 视频和 AAC 音轨的 MP4 文件。\r\n\r\n" +
        "本机播放\r\n点「本机」进入片库，选片即可在电脑上看。完整版可显示内嵌文字字幕，点播放器底栏的「字幕」可关闭或重新开启。\r\n\r\n" +
        "声音断续\r\n打开「音频兼容」可把第一条音轨转成 AAC，保留原画面。MiTVCast 电视版 1.15 起可保留一条内嵌文字字幕，1.16 起可用遥控器快进或快退。跳转会从目标附近的关键帧重新缓冲。旧电视端或 DLNA 请用电脑进度条跳转。\r\n\r\n" +
        "快捷键\r\nCtrl+O 选择视频，回车开始投屏，空格暂停或继续。投屏期间请保持应用运行。",
        "投屏帮助", MessageBoxButton.OK, MessageBoxImage.Information);
}
