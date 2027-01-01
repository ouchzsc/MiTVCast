using System.ComponentModel;
using System.IO;
using System.Text.RegularExpressions;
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
    internal string? FeaturedId => (Feature.DataContext as Tile)?.Id;
    public static readonly DependencyProperty ColumnsProperty =
        DependencyProperty.Register(nameof(Columns), typeof(int), typeof(LibraryShelf), new PropertyMetadata(4));
    public int Columns { get => (int)GetValue(ColumnsProperty); private set => SetValue(ColumnsProperty, value); }
    private bool manageNotice;

    public LibraryShelf()
    {
        InitializeComponent();
        SizeChanged += (_, _) =>
        {
            Columns = ActualWidth < 848 ? 3 : ActualWidth > 1160 ? 5 : 4;
            Feature.Height = Math.Min(345, Math.Max(202, ActualHeight * 0.415));
        };
        OutputButton.Visibility = ClassicButton.Visibility = Notice.Visibility = Pager.Visibility = Visibility.Collapsed;
    }

    private static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    private Geometry IconFor(HomeDevice device) => (Geometry)FindResource(device.Kind == HomeDeviceKind.TV
        ? "TV" : device.Art.EndsWith("/mac.png", StringComparison.Ordinal) ? "Mac" : "PC");

    private void Header(HomeDevice device, string backLabel, bool sources)
    {
        visible.Clear();
        Feature.DataContext = null;
        Feature.Visibility = Compact.Visibility = Visibility.Collapsed;
        Identity.Visibility = RowHeading.Visibility = Visibility.Visible;
        SourceLabel.Text = device.Name;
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
        int total, int offset, IReadOnlyList<LibraryItem> items, bool episodeView = false)
    {
        Header(source, backLabel, false);
        if (!string.IsNullOrWhiteSpace(folderLabel)) SectionTitle.Text = folderLabel;
        SetOutput(outputName);
        OutputButton.Visibility = Visibility.Visible;
        var entries = items.Where(Displayable).ToArray();
        if (entries.Length == 0 && total <= VideoLibrary.PageSize)
        {
            DisplayNotice("这个文件夹里还没有可播放的视频。", source.Kind == HomeDeviceKind.Local);
            return;
        }

        int count = total - (items.Count - entries.Length);
        SectionNote.Text = total == items.Count && !entries.Any(i => i.Folder) ? $"{count} 个视频" : $"{count} 项";
        var tiles = entries.Select(i => new Tile(i)).ToArray();
        if (episodeView) Tile.CompactEpisodes(tiles, folderLabel, offset > 0 || total > items.Count);
        foreach (var tile in tiles) visible[tile.Id] = tile;
        Identity.Visibility = Visibility.Collapsed;
        Compact.Visibility = Visibility.Visible;
        // Keep the featured item stable while images arrive. Use only a real playable item
        // or an explorable collection. Do not repeat it among the cards.
        var featured = offset != 0 ? null : episodeView ? tiles.FirstOrDefault(t => !t.Folder) :
            tiles.Where(t => !t.PlainFolder).OrderBy(t => t.Priority).FirstOrDefault();
        Feature.DataContext = featured;
        Feature.Visibility = Show(featured != null);
        var rest = tiles.Where(tile => tile != featured).ToArray();
        RowHeading.Visibility = Movies.Visibility = Show(rest.Length > 0);
        Movies.ItemsSource = rest;
        pageStart = offset;
        const int size = VideoLibrary.PageSize;
        Pager.Visibility = Show(total > size);
        PreviousButton.IsEnabled = offset >= size;
        NextButton.IsEnabled = offset < total - size;
        PageLabel.Text = $"{offset / size + 1} / {(total - 1) / size + 1}";
    }

    internal static bool Displayable(LibraryItem item) => item.Folder ||
        !item.Name.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase);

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
        if (visible.TryGetValue(id, out var tile) && !tile.PlainFolder) tile.Update(image, duration);
    }

    private sealed class Tile : INotifyPropertyChanged
    {
        public string Id { get; }
        public string Name { get; }
        public string Title { get; private set; }
        public bool Folder { get; }
        public bool Collection { get; }
        public bool PlainFolder => Folder && !Collection;
        public string Action { get; }
        public string Kind { get; private set; }
        public int Priority { get; }
        public string Time { get; private set; } = "";
        public ImageSource? Poster { get; private set; }
        public event PropertyChangedEventHandler? PropertyChanged;

        internal Tile(LibraryItem item)
        {
            Id = item.Id;
            Name = item.Name;
            Folder = item.Folder;
            Collection = item.Episodes != null && Folder;
            if (Collection) Time = item.Episodes > 0 ? $"{item.Episodes} 集" : "合集";
            Action = !Folder ? "播放" : item.Episodes > 0 ? "选集" : "打开";
            Kind = Folder ? (item.Episodes > 0 ? "剧集" : "视频合集") : "视频";
            // Avoid promoting trailers, short clips, screen capture folders or other collections above a feature.
            Priority = Folder ? (item.Episodes > 0 ? 1 : 3) : item.Size >= 256L * 1024 * 1024 ? 0 : 2;
            int dot = Name.LastIndexOf('.');
            Title = !Folder && dot > 0 && VideoServer.Formats.ContainsKey(Name.Substring(dot))
                ? Name.Substring(0, dot) : Name;
        }

        // Deliberately narrower than catalog detection. Ambiguous ranges, extras and unrelated
        // videos keep their full titles. Name remains the original file name for every tile.
        private static readonly Regex Episode = new(
            @"(?<![a-z0-9])S(?<season>[0-9]{1,2})[ ._-]*E(?<number>[0-9]{1,3})(?![a-z0-9])" +
            @"|(?:第\s*(?<season>[0-9]{1,2})\s*季\s*)?第\s*(?<number>[0-9]{1,4})\s*集",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex Extra = new(
            @"(?<![\p{L}0-9])(?:广告|廣告|预告片?|預告片?|样片|樣片|花絮)(?!\p{L})|(?<![a-z0-9])(?:ads?|sample|trailer|ncop|nced)(?![a-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly char[] Separators = { ' ', '.', '-', '_', '·', '—' };

        internal static void CompactEpisodes(Tile[] tiles, string folder, bool paged)
        {
            var episodes = new List<(Tile Tile, string Show, int? Season, int Number, string Caption)>();
            foreach (var tile in tiles)
            {
                if (tile.Folder || Extra.IsMatch(tile.Title)) continue;
                var match = Episode.Match(tile.Title);
                if (!match.Success || match.NextMatch().Success) continue;
                var season = match.Groups["season"];
                string caption = tile.Title.Substring(match.Index + match.Length).TrimStart(Separators);
                if (Regex.IsMatch(caption, @"^(?:[Ee]?[0-9]{1,3})(?:$|[ ._-])")) continue;
                episodes.Add((tile, tile.Title.Substring(0, match.Index).TrimEnd(Separators),
                    season.Success ? int.Parse(season.Value) : null, int.Parse(match.Groups["number"].Value), caption));
            }

            var shows = episodes.Where(e => e.Show.Length > 0).Select(e => e.Show).ToArray();
            bool common = shows.Length > 1 && shows.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1;
            bool keepSeason = paged || episodes.Where(e => e.Season.HasValue).Select(e => e.Season).Distinct().Count() > 1;
            var labels = new List<(Tile Tile, string Label)>();
            foreach (var e in episodes)
            {
                if (e.Show.Length > 0 && !common && !e.Show.Equals(folder, StringComparison.OrdinalIgnoreCase)) continue;
                string season = keepSeason && e.Season.HasValue ? $"第 {e.Season} 季 " : "";
                labels.Add((e.Tile, season + $"第 {e.Number} 集" + (e.Caption.Length == 0 ? "" : " · " + e.Caption)));
            }
            // Don't collapse distinct cuts of the same episode into indistinguishable cards.
            foreach (var group in labels.GroupBy(pair => pair.Label, StringComparer.OrdinalIgnoreCase))
                if (group.Count() == 1)
                {
                    var tile = group.First().Tile;
                    tile.Title = group.Key;
                    tile.Kind = "剧集";
                }
        }

        internal void Update(byte[]? bytes, int seconds)
        {
            // Duration and preview can arrive separately. A failed preview must not hide either.
            if (!Folder && seconds > 0)
            {
                Time = seconds >= 3600 ? $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}" :
                    $"{seconds / 60:00}:{seconds % 60:00}";
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Time)));
            }
            if (bytes == null || bytes.Length == 0 || bytes.Length > ThumbnailImage.MaxDesktopJpegBytes) return;
            try
            {
                using var stream = new MemoryStream(bytes, writable: false);
                var decoder = new JpegBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
                var frame = decoder.Frames[0];
                int width = ThumbnailImage.Width(ThumbnailProfile.Desktop);
                if (frame.PixelWidth <= 0 || frame.PixelWidth > width ||
                    frame.PixelHeight <= 0 || frame.PixelHeight > width * 9 / 16) return;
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
