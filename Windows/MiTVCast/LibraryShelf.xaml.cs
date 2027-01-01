using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MiTVCast;

public partial class LibraryShelf : UserControl
{
    internal event Action? Back, Details, ChooseOutput, Manage, Retry, Classic, Help;
    internal event Action<string>? PickItem, PickComputer;
    internal event Action<int>? Page;

    private readonly Dictionary<string, Tile> visible = new(StringComparer.Ordinal);
    private int pageStart;
    private bool manageNotice;

    public LibraryShelf()
    {
        InitializeComponent();
        OutputButton.Visibility = ClassicButton.Visibility = Notice.Visibility = Pager.Visibility = Visibility.Collapsed;
    }

    private static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    private Geometry IconFor(HomeDevice device) => (Geometry)FindResource(device.Kind == HomeDeviceKind.TV
        ? "TV" : device.Art.EndsWith("/mac.png", StringComparison.Ordinal) ? "Mac" : "PC");

    private void Header(HomeDevice device, string backLabel, bool sources)
    {
        visible.Clear();
        Movies.ItemsSource = Sources.ItemsSource = null;
        Movies.Visibility = Sources.Visibility = Notice.Visibility = Pager.Visibility = Visibility.Collapsed;
        Busy.IsIndeterminate = false;
        Route.Text = backLabel;
        BackButton.ToolTip = "返回" + backLabel;
        PlatformIcon.Data = IconFor(device);
        bool local = device.Kind == HomeDeviceKind.Local;
        Platform.Text = local ? "Windows" : device.Caption;
        Status.Text = local ? "本机" : "在线";
        DeviceName.Text = device.Name;
        if ((Hardware.Source as BitmapImage)?.UriSource?.AbsoluteUri != device.Art)
            Hardware.Source = new BitmapImage(new Uri(device.Art));
        MoreButton.Visibility = Show(!sources);
        ClassicButton.Visibility = Show(sources);
        OutputButton.Visibility = Visibility.Collapsed;
        SectionTitle.Text = sources ? "在" + device.Name + "上看" : "共享视频";
        SectionNote.Text = sources ? "选择提供视频的电脑" : "";
        Scroller.ScrollToTop();
    }

    internal void ShowVideos(HomeDevice source, string backLabel, string folderLabel, string outputName,
        int total, int offset, IReadOnlyList<LibraryItem> items)
    {
        Header(source, backLabel, false);
        if (!string.IsNullOrWhiteSpace(folderLabel)) SectionTitle.Text = folderLabel;
        SetOutput(outputName);
        OutputButton.Visibility = Visibility.Visible;
        if (items.Count == 0)
        {
            DisplayNotice("这个文件夹里还没有可播放的视频。", source.Kind == HomeDeviceKind.Local);
            return;
        }

        SectionNote.Text = total == items.Count && !items.Any(i => i.Folder) ? $"{total} 个视频" : $"{total} 项";
        var tiles = items.Select(i => new Tile(i)).ToArray();
        foreach (var tile in tiles) visible[tile.Id] = tile;
        Movies.ItemsSource = tiles;
        Movies.Visibility = Visibility.Visible;
        pageStart = offset;
        const int size = VideoLibrary.PageSize;
        Pager.Visibility = Show(total > size);
        PreviousButton.IsEnabled = offset >= size;
        NextButton.IsEnabled = offset < total - size;
        PageLabel.Text = $"{offset / size + 1} / {(total - 1) / size + 1}";
    }

    internal void SetOutput(string outputName)
    {
        OutputIcon.Data = (Geometry)FindResource(outputName == "这台电脑" ? "PC" : "TV");
        OutputLabel.Text = "在" + outputName + "上播放";
        OutputButton.ToolTip = OutputLabel.Text;
    }

    internal ImageSource? PreviewFor(string id) => visible.TryGetValue(id, out var item) ? item.Poster : null;

    internal void ShowSources(HomeDevice tv, IReadOnlyList<HomeDevice> computers, bool localShared)
    {
        Header(tv, "全部设备", true);
        var rows = computers.Where(d => d.Kind != HomeDeviceKind.TV)
            .OrderByDescending(d => d.Kind == HomeDeviceKind.Local).Select(d => new
            {
                Computer = d,
                Icon = IconFor(d),
                Note = d.Kind == HomeDeviceKind.Local ? "本机 · " + (localShared ? "浏览共享视频" : "暂未共享") :
                    d.Caption.Contains(" · ") ? d.Caption : "浏览共享视频"
            }).ToArray();
        if (rows.Length == 0) { DisplayNotice("没有找到可提供视频的电脑。", false); return; }
        Sources.ItemsSource = rows;
        Sources.Visibility = Visibility.Visible;
    }

    internal void ShowMessage(HomeDevice source, string backLabel, string message, bool settings)
    {
        Header(source, backLabel, false);
        DisplayNotice(message, settings, !settings && message.StartsWith("正在", StringComparison.Ordinal));
    }

    private void DisplayNotice(string message, bool settings, bool loading = false)
    {
        manageNotice = settings;
        NoticeText.Text = message;
        Notice.Visibility = Visibility.Visible;
        NoticeButton.Visibility = Show(!loading);
        NoticeButton.Content = settings ? "管理共享" : "重新加载";
        Busy.IsIndeterminate = loading;
        Busy.Visibility = Show(loading);
    }

    internal void SetPreview(string id, byte[]? image, int duration)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => SetPreview(id, image, duration)));
            return;
        }
        if (visible.TryGetValue(id, out var tile) && !tile.Folder) tile.Update(image, duration);
    }

    private sealed class Tile : INotifyPropertyChanged
    {
        public string Id { get; }
        public string Name { get; }
        public string Title { get; }
        public bool Folder { get; }
        public string Time { get; private set; } = "";
        public ImageSource? Poster { get; private set; }
        public event PropertyChangedEventHandler? PropertyChanged;

        internal Tile(LibraryItem item)
        {
            Id = item.Id;
            Name = item.Name;
            Folder = item.Folder;
            int dot = Name.LastIndexOf('.');
            Title = !Folder && dot > 0 && VideoServer.Formats.ContainsKey(Name.Substring(dot))
                ? Name.Substring(0, dot) : Name;
        }

        internal void Update(byte[]? bytes, int seconds)
        {
            // Duration and preview can arrive separately. A failed preview must not hide either.
            if (seconds > 0)
            {
                Time = seconds >= 3600 ? $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}" :
                    $"{seconds / 60:00}:{seconds % 60:00}";
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Time)));
            }
            if (bytes == null || bytes.Length == 0 || bytes.Length > ThumbnailImage.MaxJpegBytes) return;
            try
            {
                using var stream = new MemoryStream(bytes, writable: false);
                var decoder = new JpegBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
                var frame = decoder.Frames[0];
                if (frame.PixelWidth is <= 0 or > 400 || frame.PixelHeight is <= 0 or > 240) return;
                var bitmap = new WriteableBitmap(frame);
                bitmap.Freeze();
                Poster = bitmap;
            }
            catch (Exception ex) when (ex is IOException or FormatException or NotSupportedException or ArgumentException
                or InvalidOperationException or System.Runtime.InteropServices.COMException) { return; }
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Poster)));
        }
    }

    private void BackClicked(object sender, RoutedEventArgs e) => Back?.Invoke();
    private void DetailsClicked(object sender, RoutedEventArgs e) => Details?.Invoke();
    private void OutputClicked(object sender, RoutedEventArgs e) => ChooseOutput?.Invoke();
    private void ManageClicked(object sender, RoutedEventArgs e) => Manage?.Invoke();
    private void HelpClicked(object sender, RoutedEventArgs e) => Help?.Invoke();
    private void ClassicClicked(object sender, RoutedEventArgs e) => Classic?.Invoke();
    private void NoticeClicked(object sender, RoutedEventArgs e)
    {
        if (manageNotice) Manage?.Invoke();
        else Retry?.Invoke();
    }
    private void PreviousClicked(object sender, RoutedEventArgs e)
    {
        if (PreviousButton.IsEnabled) Page?.Invoke(pageStart - VideoLibrary.PageSize);
    }
    private void NextClicked(object sender, RoutedEventArgs e)
    {
        if (NextButton.IsEnabled) Page?.Invoke(pageStart + VideoLibrary.PageSize);
    }
    private void ItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Tile item } && visible.TryGetValue(item.Id, out var current) && current == item)
            PickItem?.Invoke(item.Id);
    }
    private void ComputerClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string key }) PickComputer?.Invoke(key);
    }
}
