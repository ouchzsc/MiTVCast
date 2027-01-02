using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace MiTVCast;

internal partial class CinemaShelf
{
    internal Func<Uri, CancellationToken, Task<IReadOnlyList<OnlineEntry>>> ReadEpisodes { get; set; } =
        OnlineFeed.CinemaEpisodesAsync;
    private const int PageSize = 40;
    private CancellationTokenSource? detailRequest;
    private CinemaTitle? detailTitle;
    private Control? previousFocus;
    private Line[] lines = Array.Empty<Line>();
    private Line? SelectedLine => Lines.SelectedIndex >= 0 && Lines.SelectedIndex < lines.Length ? lines[Lines.SelectedIndex] : null;
    private OnlineEntry? Next => SelectedLine?.Entries.FirstOrDefault(item => Resume(item) > 0) ??
                                 SelectedLine?.Entries.FirstOrDefault();
    private bool changingLine;

    private sealed class Line
    {
        internal CinemaVariant Variant = null!;
        internal string Name = "";
        internal OnlineEntry[] Entries = Array.Empty<OnlineEntry>();
    }

    private void ClearDetail()
    {
        Stop(ref detailRequest);
        detailTitle = null;
        Detail.Visibility = Visibility.Collapsed;
        DetailFeature.Content = null;
        Lines.ItemsSource = Pages.ItemsSource = null;
        lines = Array.Empty<Line>();
        Episodes.Children.Clear();
        Browse.Visibility = Visibility.Visible;
        if (previousFocus?.IsVisible == true) previousFocus.Focus();
        previousFocus = null;
    }

    private async void OpenDetail(CinemaTitle item, bool autoplay, Control? focus)
    {
        if (browser is not { } catalog) return;
        Stop(ref detailRequest);
        detailRequest = new CancellationTokenSource();
        var token = detailRequest.Token;
        previousFocus = focus;
        detailTitle = item;
        lines = Array.Empty<Line>();
        Lines.ItemsSource = Pages.ItemsSource = null;
        Episodes.Children.Clear();
        Browse.Visibility = Visibility.Collapsed;
        Detail.Visibility = DetailStatus.Visibility = Visibility.Visible;
        DetailScroll.ScrollToTop();
        Choices.Visibility = RetryDetail.Visibility = Visibility.Collapsed;
        DetailInfo.Text = "正在读取播放线路…";
        CloseDetail.Focus();
        RenderTitle();
        try
        {
            var resolved = await catalog.ResolveAsync(item, token);
            if (token.IsCancellationRequested) return;
            detailTitle = resolved;
            RenderTitle();
            using var limit = new SemaphoreSlim(4);
            async Task<Line[]> Read(CinemaVariant variant)
            {
                await limit.WaitAsync(token);
                try
                {
                    var entries = await ReadEpisodes(variant.Url, token);
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    var groups = entries.Where(i => i.IsEpisode && !i.IsFolder && !i.IsSite &&
                        !OnlineFeed.LocalHost(i.Url) && OnlineCast.DirectAddress(i.Url) &&
                        seen.Add(i.Url.AbsoluteUri)).GroupBy(i => i.Group).ToArray();
                    return groups.Select(group => new Line
                    {
                        Name = variant.Name + (groups.Length > 1 ? " · " + VodSite.Label(group.Key, "线路") : ""),
                        Variant = variant, Entries = group.ToArray()
                    }).ToArray();
                }
                catch (Exception) { return Array.Empty<Line>(); }
                finally { limit.Release(); }
            }
            var found = await Task.WhenAll(resolved.Variants.Select(Read));
            if (token.IsCancellationRequested) return;
            lines = found.SelectMany(group => group).ToArray();
            if (lines.Length == 0) { NoEpisodes(); return; }
            foreach (var line in lines)
                foreach (var entry in line.Entries)
                    entry.PlaybackTitle = entry.Title == resolved.Title ? resolved.Title :
                        resolved.Title + " · " + VodSite.Label(entry.Title, "在线视频");
            Choices.Visibility = Visibility.Visible;
            DetailStatus.Visibility = Show(found.Any(group => group.Length == 0));
            DetailInfo.Text = "部分线路暂时不可用";
            var position = library.Position(resolved);
            Lines.ItemsSource = lines.Select((line, index) => $"{index + 1} · {line.Name}").ToList();
            Lines.SelectedIndex = Math.Max(0, Array.FindIndex(lines,
                line => line.Entries.Any(entry => position?.Resume(line.Variant, entry) > 0)));
            if (autoplay && Next is { } next && (position == null || Resume(next) > 0) && IsEnabled) Play(next);
        }
        catch (Exception)
        {
            if (!token.IsCancellationRequested) NoEpisodes();
        }
    }

    private void NoEpisodes()
    {
        DetailStatus.Visibility = RetryDetail.Visibility = Visibility.Visible;
        DetailInfo.Text = "暂时找不到可用的播放地址。";
    }

    private static string Clock(int seconds) =>
        (seconds >= 3600 ? $"{seconds / 3600}:" : "") + $"{seconds / 60 % 60:00}:{seconds % 60:00}";

    private int Resume(OnlineEntry episode) => detailTitle != null && SelectedLine is { } line
        ? library.Position(detailTitle)?.Resume(line.Variant, episode) ?? 0 : 0;

    private void RenderTitle()
    {
        if (detailTitle is not { } item) return;
        var next = Next;
        int start = next != null ? Resume(next) : 0;
        var card = new Card(item, library) { Detail = true, Ready = next != null, ResumeHere = start > 0 };
        DetailFeature.Content = card;
        FetchPicture(card);
        Position.Text = start > 0 ? $"上次看到 {next!.Title}  ·  {Clock(start)}" : "";
        Director.Visibility = Show(item.Director.Length > 0);
        Actors.Visibility = Show(item.Actors.Length > 0);
        Director.Text = "导演    " + item.Director;
        Actors.Text = "主演    " + item.Actors;
        Synopsis.Text = item.Overview;
        Synopsis.Visibility = Show(item.Overview.Length > 70);
    }

    private void RetryClick(object sender, RoutedEventArgs e)
    {
        if (detailTitle != null) OpenDetail(detailTitle, false, previousFocus);
    }

    private void LineChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SelectedLine is not { } line) return;
        int total = line.Entries.Length;
        EpisodeLabel.Text = total > 1 ? "选集" : "播放线路";
        Count.Text = total > 1 ? $"共 {total} 集" : "";
        changingLine = true;
        Pages.Visibility = Show(total > PageSize);
        Pages.ItemsSource = Enumerable.Range(0, (total + PageSize - 1) / PageSize)
            .Select(i => $"{i * PageSize + 1} – {Math.Min(total, (i + 1) * PageSize)}").ToList();
        Pages.SelectedIndex = Array.IndexOf(line.Entries, Next) / PageSize;
        changingLine = false;
        RenderTitle();
        RenderEpisodes();
    }

    private void PageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!changingLine && Pages.SelectedIndex >= 0) RenderEpisodes();
    }

    private void RenderEpisodes(OnlineEntry? focus = null)
    {
        Episodes.Children.Clear();
        if (SelectedLine is not { } line || line.Entries.Length < 2) return;
        foreach (var entry in line.Entries.Skip(Pages.SelectedIndex * PageSize).Take(PageSize))
        {
            var remote = new Button
            {
                Style = (Style)FindResource("Symbol"), Content = "\uE7F4", ToolTip = "投电视 · " + entry.Title,
                Width = 33, Height = 32, DataContext = entry
            };
            AutomationProperties.SetName(remote, "投电视 · " + entry.Title);
            remote.Click += (_, _) => { if (CanCast(entry)) Cast?.Invoke(entry); };
            var play = new Button
            {
                Style = (Style)FindResource("Bare"), Height = 40, DataContext = entry,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, ToolTip = "在本机播放 · " + entry.Title,
                Content = new TextBlock { Text = "▶  " + entry.Title, TextTrimming = TextTrimming.CharacterEllipsis }
            };
            AutomationProperties.SetName(play, "播放 · " + entry.Title);
            play.Click += (_, _) => Play(entry);
            DockPanel.SetDock(remote, Dock.Right);
            var row = new DockPanel();
            row.Children.Add(remote);
            row.Children.Add(play);
            Episodes.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1), Margin = new Thickness(5),
                BorderBrush = (Brush)FindResource(Resume(entry) > 0 ? "Sea" : "Edge"),
                Background = (Brush)FindResource("Card"), Child = row
            });
            if (entry == focus) play.Focus();
        }
    }

    internal bool CanCast(OnlineEntry entry) =>
        Detail.IsVisible && SelectedLine != null && SelectedLine.Entries.Contains(entry);

    internal event Action<OnlinePlayer, Action>? PlayRequested;

    private void Play(OnlineEntry episode)
    {
        if (detailTitle is not { } item || SelectedLine is not { } line || !CanCast(episode)) return;
        var player = new OnlinePlayer(episode.Url, episode.PlaybackTitle, false, line.Name, Resume(episode));
        var collection = library;
        player.Progress += (elapsed, duration) => collection.Update(item, line.Variant, episode, elapsed, duration);
        PlayRequested?.Invoke(player, () =>
        {
            if (detailTitle != item) return;
            RenderTitle();
            CloseDetail.Focus();
            RenderEpisodes(episode);
            RefreshSaved();
        });
    }
}
