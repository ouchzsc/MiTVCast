using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MiTVCast;

public partial class LibraryShelf : UserControl
{
    internal event Action? Back, Details, ChooseOutput, Manage, Retry, Classic, Help, ChooseFolder;
    internal event Action<string>? PickItem, PickComputer;
    internal event Action<int>? Page;

    private readonly Dictionary<string, Tile> visible = new(StringComparer.Ordinal);
    private int pageStart;
    internal string? FeaturedId => (Feature.DataContext as Tile)?.Id;
    public static readonly DependencyProperty ColumnsProperty =
        DependencyProperty.Register(nameof(Columns), typeof(int), typeof(LibraryShelf), new PropertyMetadata(4));
    public int Columns { get => (int)GetValue(ColumnsProperty); private set => SetValue(ColumnsProperty, value); }
    private bool chooseFolder;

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
        foreach (var button in new[] { MoreButton, CompactDetails })
        {
            string label = local ? "本机片库与设置" : "设备详情与权限";
            button.ToolTip = label;
            System.Windows.Automation.AutomationProperties.SetName(button, label);
        }
        Platform.Text = local ? "Windows" : device.Caption;
        Status.Text = local ? "本机" : "在线";
        DeviceName.Text = device.Name;
        if ((Hardware.Source as BitmapImage)?.UriSource?.AbsoluteUri != device.Art)
            Hardware.Source = new BitmapImage(new Uri(device.Art));
        MoreButton.Visibility = Show(!sources);
        ClassicButton.Visibility = Show(sources);
        OutputButton.Visibility = Visibility.Collapsed;
        SectionTitle.Text = sources ? "在" + device.Name + "上看" : local ? "本机片库" : "共享视频";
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
            tiles.FirstOrDefault(t => t.FeatureCandidate || t.DatedCollection) ?? tiles.FirstOrDefault(t => !t.PlainFolder);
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

    internal void ShowSources(HomeDevice tv, IReadOnlyList<HomeDevice> computers, bool hasLocalFolder)
    {
        Header(tv, "全部设备", true);
        var rows = computers.Where(d => d.Kind != HomeDeviceKind.TV)
            .OrderByDescending(d => d.Kind == HomeDeviceKind.Local).Select(d => new
            {
                Computer = d,
                Icon = IconFor(d),
                Note = d.Kind == HomeDeviceKind.Local ? "本机 · " + (hasLocalFolder ? "浏览本机片库" : "选择视频文件夹") :
                    d.Caption.Contains(" · ") ? d.Caption : "浏览共享视频"
            }).ToArray();
        if (rows.Length == 0) { DisplayNotice("没有找到可提供视频的电脑。", false); return; }
        Sources.ItemsSource = rows;
        Sources.Visibility = Visibility.Visible;
    }

    internal void ShowMessage(HomeDevice source, string backLabel, string message, bool folderPicker)
    {
        Header(source, backLabel, false);
        DisplayNotice(message, folderPicker, !folderPicker && message.StartsWith("正在", StringComparison.Ordinal));
    }

    private void DisplayNotice(string message, bool folderPicker, bool loading = false)
    {
        chooseFolder = folderPicker;
        NoticeText.Text = message;
        Notice.Visibility = Visibility.Visible;
        NoticeButton.Visibility = Show(!loading);
        NoticeButton.Content = folderPicker ? "选择本机文件夹" : "重新加载";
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

    internal void SetBackdrop(string id, BitmapSource image)
    {
        if (Feature.DataContext is Tile tile && tile.Id == id) tile.SetPoster(image);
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
        // Follow the source's ordering even for a compact encode of the newest film.
        internal bool FeatureCandidate => !Folder && !LibraryEntry.IsExtraTitle(Title);
        internal bool DatedCollection { get; }
        public string Time { get; private set; } = "";
        public ImageSource? Poster { get; private set; }
        public event PropertyChangedEventHandler? PropertyChanged;

        internal Tile(LibraryItem item)
        {
            Id = item.Id;
            Name = item.Name;
            Folder = item.Folder;
            Collection = item.Episodes != null && Folder;
            DatedCollection = Collection && LibraryEntry.FilmYear(Name) > 0;
            if (Collection) Time = item.Episodes > 0 ? $"{item.Episodes} 集" : "合集";
            Action = !Folder ? "播放" : item.Episodes > 0 ? "选集" : "打开";
            Kind = Folder ? (item.Episodes > 0 ? "剧集" : "视频合集") : "视频";
            int dot = Name.LastIndexOf('.');
            Title = !Folder && dot > 0 && VideoServer.Formats.ContainsKey(Name.Substring(dot))
                ? Name.Substring(0, dot) : Name;
        }

        // Deliberately narrower than catalog detection. Ambiguous ranges, extras and unrelated
        // videos keep their full titles. Name remains the original file name for every tile.
        private static readonly Regex Episode = new(
            @"(?<![a-z0-9])(?:(?:S(?:eason)?[ ._-]*(?<season>[0-9]{1,2})[ ._-]*)?Ep?[ ._-]*|(?<season>[0-9]{1,2})x)(?<number>[0-9]{1,3})(?![a-z0-9])" +
            @"|(?:第\s*(?<season>[0-9]{1,2})\s*季\s*)?第\s*(?<number>[0-9]{1,4})\s*集",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly char[] Separators = { ' ', '.', '-', '_', '·', '—' };
        private static readonly Regex SeasonSuffix = new(
            @"(?:第\s*[0-9零〇一二三四五六七八九十百两]{1,6}\s*季|最终季|最終季|S(?:eason)?[ ._-]*[0-9]{1,2})(?:[ ._-]*Part[ ._-]*[0-9]{1,2})?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static void CompactEpisodes(Tile[] tiles, string folder, bool paged)
        {
            var episodes = new List<(Tile Tile, string Show, int? Season, int Number, string Caption)>();
            foreach (var tile in tiles)
            {
                if (!tile.FeatureCandidate) continue;
                var match = Episode.Match(tile.Title);
                if (!match.Success || match.NextMatch().Success) continue;
                var season = match.Groups["season"];
                // Keep the separator until we distinguish "S02E03 - 123" from "S02E03-04".
                string suffix = tile.Title.Substring(match.Index + match.Length);
                string caption = suffix.TrimStart(Separators);
                if (!Regex.IsMatch(suffix, @"^\s+-\s+[0-9]") &&
                    Regex.IsMatch(caption, @"^(?:[~～至到–]\s*)?[Ee]?[0-9]{1,3}(?:$|[ ._-])")) continue;
                episodes.Add((tile, tile.Title.Substring(0, match.Index).TrimEnd(Separators),
                    season.Success ? int.Parse(season.Value) : null, int.Parse(match.Groups["number"].Value), caption));
            }

            var shows = episodes.Where(e => e.Show.Length > 0).Select(e => e.Show).ToArray();
            bool common = shows.Length > 1 && shows.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1;
            // A single episode has no neighbours to establish its series. Match the title
            // against the folder without its optional season and premiere year suffixes.
            string undated = LibraryEntry.WithoutTrailingYearTag(folder).TrimEnd(Separators);
            string show = SeasonSuffix.Replace(undated, "").TrimEnd(Separators);
            var repeated = episodes.GroupBy(e => e.Number)
                .Where(g => g.Where(e => e.Season.HasValue).Select(e => e.Season).Distinct().Count() > 1)
                .Select(g => g.Key).ToArray();
            var labels = new List<(Tile Tile, string Label, string Caption)>();
            foreach (var e in episodes)
            {
                if (e.Show.Length > 0 && !common && !e.Show.Equals(folder, StringComparison.OrdinalIgnoreCase) &&
                    !e.Show.Equals(undated, StringComparison.OrdinalIgnoreCase) &&
                    !e.Show.Equals(show, StringComparison.OrdinalIgnoreCase)) continue;
                string season = e.Season.HasValue && (paged || repeated.Contains(e.Number)) ? $"第 {e.Season} 季 · " : "";
                labels.Add((e.Tile, season + $"第 {e.Number} 集", e.Caption));
            }
            // Don't collapse distinct cuts of the same episode into indistinguishable cards.
            foreach (var group in labels.GroupBy(pair => pair.Label, StringComparer.OrdinalIgnoreCase))
            {
                bool multiple = group.Count() > 1;
                if (multiple && group.Select(pair => pair.Caption).Distinct(StringComparer.OrdinalIgnoreCase).Count() != group.Count())
                    continue;
                foreach (var pair in group)
                {
                    pair.Tile.Title = multiple && pair.Caption.Length > 0 ? $"{group.Key} · {pair.Caption}" : group.Key;
                    pair.Tile.Kind = "剧集";
                }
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
            if (ThumbnailImage.Decode(bytes, ThumbnailProfile.Desktop) is { } bitmap) SetPoster(bitmap);
        }

        internal void SetPoster(BitmapSource bitmap)
        {
            if (Poster is BitmapSource current && current.PixelWidth > bitmap.PixelWidth) return;
            Poster = bitmap;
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
        if (chooseFolder) ChooseFolder?.Invoke();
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
