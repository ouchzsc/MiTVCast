using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MiTVCast;

public partial class OnlineShelf : UserControl
{
    private string folder = "";
    private Action? home;
    internal event Action<OnlineEntry, bool>? CastRequested;
    internal event Action? PlaybackChanged;
    internal OnlinePlayer? Player => PlayerHost.Child as OnlinePlayer;
    private OnlineSubscriptions? storage;
    private List<OnlineSubscription> sources = new();
    private IReadOnlyList<OnlineEntry> items = Array.Empty<OnlineEntry>();
    private readonly Stack<(Uri link, string name, string filter, string? group, int index, Uri? site)> history = new();
    private CancellationTokenSource? pending;
    private CancellationTokenSource? checking;
    private readonly HashSet<string> hidden = new(StringComparer.Ordinal);
    private string? retryGroup, imported;
    internal bool Checking => checking != null;
    internal Func<Uri, CancellationToken, Task<bool>> IsUnavailable { get; set; } = OnlineAvailability.IsUnavailableAsync;
    private Uri? page;
    private Uri? site;
    private bool live, updating, confirmRemove;
    private int editIndex = -1;
    private int currentPage;
    public bool IsLive => live;

    public OnlineShelf()
    {
        InitializeComponent();
        guideTimer.Tick += (_, _) => LoadGuide(automatic: true);
        Cinema.Return += () => home?.Invoke();
        Cinema.Manage += () =>
        {
            Cinema.Close();
            SourceBrowser.Visibility = Visibility.Visible;
            Bind(0);
        };
        Cinema.Cast += item => CastRequested?.Invoke(item, false);
        Cinema.PlayRequested += ShowPlayer;
    }

    private bool HasCinema => !live && sources.Any(VodSite.Eligible);

    private void ShowCinema()
    {
        history.Clear();
        CancelRequest();
        page = site = null;
        updating = true;
        Sources.ItemsSource = Groups.ItemsSource = Entries.ItemsSource = null;
        updating = false;
        items = Array.Empty<OnlineEntry>();
        SourceBrowser.Visibility = Editor.Visibility = Visibility.Collapsed;
        PageContent.IsEnabled = true;
        Cinema.Open(folder, sources.Where(VodSite.Eligible).ToArray());
    }

    internal void Configure(string directory, Action returnHome)
    {
        OnlineSubscriptions.RemoveOldReaderGrants(directory);
        folder = directory;
        home = returnHome;
    }

    internal void Open(bool television)
    {
        Leave();
        live = television;
        var card = live ? HomeDevice.Live : HomeDevice.Vod;
        Heading.Text = card.Name;
        Artwork.Source = new BitmapImage(new Uri(card.Art));
        EmptyTitle.Text = "添加第一部影片";
        Hint.Text = "添加 MP4、M3U8、M3U 片单或 TVBox 纯数据接口。";
        SetBackLabel();
        storage = new OnlineSubscriptions(folder, live);
        try { sources = storage.Read(); }
        catch (Exception error) when (OnlineSubscriptions.IsStorageError(error))
        {
            EmptyTitle.Text = "无法读取订阅";
            Hint.Text = "请确认正在使用保存订阅的 Windows 账户，并检查本机文件权限。";
            EmptyTools.Visibility = Visibility.Collapsed;
            if (live) ShowGuide(true);
            else Empty.Visibility = Visibility.Visible;
            return;
        }
        EmptyTools.Visibility = Visibility.Visible;
        if (HasCinema) ShowCinema();
        else Bind(0);
    }

    internal void Leave()
    {
        Player?.Close();
        Cinema.Close();
        ShowGuide(false);
        SourceBrowser.Visibility = Visibility.Visible;
        CancelRequest();
        history.Clear();
        storage = null;
        ManageMenu.IsOpen = Groups.IsDropDownOpen = false;
        page = site = null;
        imported = retryGroup = null;
        Address.Clear();
        LabelBox.Clear();
        updating = true;
        Sources.ItemsSource = Groups.ItemsSource = Entries.ItemsSource = null;
        Search.Clear();
        updating = false;
        items = Array.Empty<OnlineEntry>();
        sources.Clear();
        Editor.Visibility = Empty.Visibility = Browser.Visibility = Tools.Visibility = Visibility.Collapsed;
    }

    private void Bind(int index)
    {
        history.Clear();
        updating = true;
        Sources.ItemsSource = sources;
        Sources.SelectedIndex = sources.Count == 0 ? -1 : Math.Min(index, sources.Count - 1);
        updating = false;
        Display();
        SelectSource();
    }

    private void Display(bool guide = false)
    {
        imported = null;
        Editor.Visibility = Visibility.Collapsed;
        PageContent.IsEnabled = true;
        Address.Clear();
        LabelBox.Clear();
        Empty.Visibility = VisibleIf(!live && sources.Count == 0);
        Tools.Visibility = VisibleIf(live || sources.Count > 0);
        GuideToggle.Visibility = VisibleIf(live && sources.Count > 0);
        ShowGuide(live && (guide || sources.Count == 0));
        SetBackLabel();
    }

    private void SetBackLabel()
    {
        var label = GuidePage.Visibility == Visibility.Visible && sources.Count > 0 ? "返回我的来源" :
            history.Count != 0 ? "上一级" : HasCinema ? "返回影视首页" : "返回选择设备";
        AutomationProperties.SetName(ReturnButton, label);
        ReturnButton.ToolTip = label + "  Esc";
    }

    private static Visibility VisibleIf(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    private void SourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updating) SelectSource();
    }

    private void SelectSource(bool checkLinks = false)
    {
        history.Clear();
        page = site = null;
        CancelRequest();
        if (Sources.SelectedItem is OnlineSubscription source) Load(source.Url, source.Name, checkLinks: checkLinks);
        else
        {
            items = Array.Empty<OnlineEntry>();
            Entries.ItemsSource = null;
            if (IsVisible) (live ? GuideReload : Start).Focus();
        }
    }

    private void CancelRequest()
    {
        var request = pending;
        pending = null;
        request?.Cancel();
        var previous = checking;
        checking = null;
        previous?.Cancel();
        hidden.Clear();
        ShowHidden.Visibility = HealthStatus.Visibility = Visibility.Collapsed;
        Progress.Text = HealthStatus.Text = "";
        ShowHidden.IsChecked = false;
    }

    private async void Load(Uri link, string name, string query = "", string? group = null, int index = 0,
        bool checkLinks = false)
    {
        CancelRequest();
        using var request = new CancellationTokenSource();
        pending = request;
        retryGroup = group;
        page = link;
        Title.Text = name;
        SetBackLabel();
        SiteSearch.Visibility = VisibleIf(site != null);
        SiteSearch.IsEnabled = false;
        // A previously recognized direct HLS address is itself the item to
        // check. Fetching it as a catalog again would turn a 404 into an
        // empty error page with no way to see the unavailable channel.
        var direct = checkLinks && items.Count == 1 && !items[0].IsFolder &&
            items[0].Url == link && items[0].IsHls
            ? items : null;
        items = Array.Empty<OnlineEntry>();
        updating = true;
        Search.Text = query;
        Search.IsEnabled = Reload.IsEnabled = false;
        Groups.ItemsSource = Entries.ItemsSource = null;
        Pager.Visibility = Filters.Visibility = Groups.Visibility = Visibility.Collapsed;
        updating = false;
        ShowStatus("正在读取…");
        try
        {
            var source = Sources.SelectedItem as OnlineSubscription;
            var television = live;
            var result = direct ?? (source?.Url == link && source.Playlist is string playlist
                ? await Task.Run(() => OnlineFeed.Imported(playlist, television, request.Token), request.Token)
                : await OnlineFeed.LoadAsync(link, live, request.Token));
            if (pending != request) return;
            var first = result.FirstOrDefault();
            currentPage = first?.Page ?? 0;
            var total = first?.PageCount ?? 0;
            if (source != null && source.Url == link && result.Count == 1 &&
                first is { IsFolder: false, IsEpisode: false } && first.Url == link)
                items = new[] { new OnlineEntry(source.Name, first.Group, link, isHls: first.IsHls) };
            else items = result.Where(item => !item.IsPage).ToArray();
            if (OnlineFeed.Parameter(link, "ids") != null)
            {
                foreach (var episode in items.Where(i => i.IsEpisode && i.Title != name))
                    episode.PlaybackTitle = name + " · " + episode.Title;
            }
            // A Type 1 endpoint can be entered directly, without a parent sites.json.
            if (site == null && history.Count == 0 && (total > 1 || items.Any(i => i.IsFolder && !i.IsSite)))
                site = link;
            SiteSearch.Visibility = VisibleIf(site != null);
            Pager.Visibility = VisibleIf(currentPage > 0 && total > 1);
            PageLabel.Text = $"{currentPage} / {total}";
            PreviousPage.IsEnabled = currentPage > 1;
            NextPage.IsEnabled = currentPage < total;
            retryGroup = null;
            var groups = items.Where(i => !i.IsSite).Select(i => i.Group).Where(s => s.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            updating = true;
            Groups.Visibility = VisibleIf(groups.Count > 0);
            Filters.Visibility = VisibleIf(items.Count > 1 || site != null || items.Any(i => i.IsSite) || query.Length > 0);
            SearchHint.Text = site != null ? "输入片名，按回车搜索" : live ? "搜索频道" : "搜索当前列表";
            groups.Insert(0, "全部分组");
            Groups.ItemsSource = groups;
            Groups.SelectedIndex = group == null ? 0 : Math.Max(0, groups.IndexOf(group));
            updating = false;
            Filter(index);
            if (checkLinks) CheckLinks();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (pending == request)
            {
                Filters.Visibility = VisibleIf(site != null);
                UpdateSearchControls();
                ShowStatus(ex is InvalidDataException ? ex.Message : "读取失败，请检查订阅地址或网络。", true);
            }
        }
        finally
        {
            if (pending == request)
            {
                pending = null;
                Reload.IsEnabled = true;
                Search.IsEnabled = items.Count > 0 || site != null;
                UpdateSearchControls();
            }
        }
    }

    // Independent of the list request: browsing, playback and another refresh
    // remain available. Only the current page can publish probe results.
    private async void CheckLinks()
    {
        var links = items.Where(item => !item.IsFolder).Select(item => item.Url)
            .GroupBy(uri => uri.AbsoluteUri, StringComparer.Ordinal).Select(g => g.First()).ToArray();
        if (links.Length == 0) return;
        using var round = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        checking = round;
        var token = round.Token;
        var probe = IsUnavailable;
        int next = 0, completed = 0, published = 0, suppressed = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        void Publish(bool finished)
        {
            if (checking != round) return;
            if (published != hidden.Count)
            {
                published = hidden.Count;
                suppressed = items.Count(IsHidden);
                ShowHidden.Visibility = Visibility.Visible;
                Filter(Entries.SelectedIndex, preserveSelection: true);
            }
            Progress.Text = finished ? "" : $"检测中 {completed}/{links.Length}";
            HealthStatus.Text = suppressed > 0 ? SuppressedLabel(suppressed) :
                finished ? $"已检查 {completed} 个地址" : "";
            if (finished && completed < links.Length)
                HealthStatus.Text += $"  ·  {links.Length - completed} 个地址暂时无法确认，已保留";
            HealthStatus.Visibility = VisibleIf(HealthStatus.Text.Length > 0);
        }
        async Task Worker()
        {
            // Access the page and its counters only on the WPF dispatcher.
            while (!token.IsCancellationRequested && next < links.Length)
            {
                var url = links[next++];
                bool unavailable = await Task.Run(() => probe(url, token), token);
                if (checking != round || token.IsCancellationRequested) return;
                if (unavailable) hidden.Add(url.AbsoluteUri);
                completed++;
            }
        }
        timer.Tick += (_, _) => Publish(false);
        Publish(false);
        timer.Start();
        try
        {
            await Task.WhenAll(Enumerable.Range(0, Math.Min(8, links.Length)).Select(_ => Worker()));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            timer.Stop();
            Publish(true);
            if (checking == round) checking = null;
        }
    }

    private bool IsHidden(OnlineEntry item) => !item.IsFolder && hidden.Contains(item.Url.AbsoluteUri);
    private string SuppressedLabel(int count) =>
        ShowHidden.IsChecked == true ? $"仅显示 {count} 项失效内容" : $"已隐藏 {count} 项失效内容";

    private void HiddenChanged(object sender, RoutedEventArgs e)
    {
        if (hidden.Count == 0) return;
        HealthStatus.Text = SuppressedLabel(items.Count(IsHidden));
        Filter(0);
    }

    private void ShowStatus(string message, bool retry = false)
    {
        Status.Text = message;
        Notice.Visibility = VisibleIf(message.Length > 0);
        Retry.Visibility = VisibleIf(retry);
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (updating) return;
        if (items.Count > 0) Filter(0);
        else UpdateSearchControls();
    }

    private string RemoteQuery => site != null && page != null ? OnlineFeed.Parameter(page, "wd") ?? "" : "";

    private void UpdateSearchControls()
    {
        SearchHint.Visibility = VisibleIf(Search.Text.Length == 0);
        ClearSearch.Visibility = VisibleIf(Search.Text.Length > 0 || RemoteQuery.Length > 0);
        SiteSearch.IsEnabled = pending == null && site != null && Search.Text.Trim().Length > 0;
    }

    private string? ActiveGroup => Groups.SelectedIndex > 0 ? Groups.SelectedItem as string : null;
    private void PageClick(object sender, RoutedEventArgs e)
    {
        if (pending != null || page == null || currentPage < 1) return;
        var link = OnlineFeed.SitePage(page, currentPage + (sender == NextPage ? 1 : -1));
        if (link == null) { ShowStatus("无法读取此页，请检查来源地址。"); return; }
        Load(link, Title.Text, RemoteQuery);
    }

    private void ClearSearchClick(object sender, RoutedEventArgs e)
    {
        Search.Clear();
        if (RemoteQuery.Length > 0 && history.Count > 0) Back();
        Search.Focus();
    }

    private void SearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || site == null) return;
        e.Handled = true;
        SearchClick(sender, e);
    }

    private void SearchClick(object sender, RoutedEventArgs e)
    {
        if (site == null || page == null || pending != null) return;
        var keyword = Search.Text.Trim();
        if (keyword.Length == 0) { Search.Focus(); return; }
        var link = OnlineFeed.SiteSearch(site, keyword);
        if (link == null) { ShowStatus("请缩短搜索词后重试。"); return; }
        if (history.Count >= 64) { ShowStatus("请先返回上一级。"); return; }
        if (RemoteQuery.Length == 0) history.Push((page, Title.Text, "", ActiveGroup, 0, site));
        Load(link, Title.Text, keyword);
    }

    private void Filter(int index, bool preserveSelection = false)
    {
        string query = site != null ? "" : Search.Text.Trim();
        var group = ActiveGroup;
        bool showHidden = ShowHidden.IsChecked == true;
        var selected = preserveSelection ? Entries.SelectedItem as OnlineEntry : null;
        var matches = items.Where(i => IsHidden(i) == showHidden &&
            (group == null || string.Equals(group, i.Group, StringComparison.OrdinalIgnoreCase)) &&
            i.Title.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
        Entries.ItemsSource = matches;
        UpdateSearchControls();
        ShowStatus(matches.Length > 0 ? "" : !showHidden && hidden.Count > 0
            ? "当前没有可显示的内容，可查看已隐藏的条目或再次刷新。" : "没有匹配的内容，换个关键词或分组试试。");
        if (matches.Length > 0)
        {
            if (selected != null && matches.Contains(selected)) Entries.SelectedItem = selected;
            else Entries.SelectedIndex = Math.Min(Math.Max(0, index), matches.Length - 1);
            if (!preserveSelection) Entries.ScrollIntoView(Entries.SelectedItem);
        }
    }

    private void EntryClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: OnlineEntry entry }) Activate(entry);
    }

    private void CastClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: OnlineEntry entry }) RequestCast(entry);
    }

    internal bool CanCast(OnlineEntry entry) => IsVisible && !GuidePage.IsVisible && !entry.IsFolder && !entry.IsSite &&
        (Cinema.IsVisible ? Cinema.CanCast(entry) : page != null && pending == null && Entries.Items.Contains(entry));

    private void RequestCast(OnlineEntry entry)
    {
        if (!CanCast(entry)) return;
        Entries.SelectedItem = entry;
        CastRequested?.Invoke(entry, live);
    }

    private void ListKey(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is Button) return;
        if (OnlineGrid.Navigate(Entries, e.Key)) { e.Handled = true; return; }
        if (e.Key is not (Key.Enter or Key.Space) ||
            Entries.SelectedItem is not OnlineEntry entry) return;
        e.Handled = true;
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Shift) RequestCast(entry);
        else Activate(entry);
    }

    private void Activate(OnlineEntry item)
    {
        if (page == null || !Entries.Items.Contains(item) || pending != null) return;
        Entries.SelectedItem = item;
        if (item.IsFolder)
        {
            if (history.Count >= 64 || item.Url == page)
            {
                ShowStatus("此目录无法继续打开，请返回上一级。");
                return;
            }
            history.Push((page, Title.Text, Search.Text, ActiveGroup, Entries.SelectedIndex, site));
            site = item.IsSite ? item.Url : null;
            Load(item.Url, item.Title);
            return;
        }

        var player = live ? new OnlinePlayer(item, Entries.Items.Cast<OnlineEntry>().Where(i => !i.IsFolder).ToArray(), Title.Text) :
            new OnlinePlayer(item.Url, item.PlaybackTitle, false, Title.Text);
        ShowPlayer(player, () =>
        {
            if (player.CurrentChannel is { } tuned && Entries.Items.Contains(tuned))
            {
                Entries.SelectedItem = tuned;
                Entries.ScrollIntoView(tuned);
            }
            if (IsVisible) Entries.Focus();
        });
    }

    private void ShowPlayer(OnlinePlayer player, Action restore)
    {
        if (Player != null || !PageContent.IsEnabled) return;
        // Keep the shelf mounted so closing the player preserves filters, the
        // selected episode page and scroll offset without another network load.
        PageContent.Visibility = Visibility.Hidden;
        PageContent.IsEnabled = false;
        player.Closed += () =>
        {
            if (Player != player) return;
            PlayerHost.Child = null;
            PageContent.IsEnabled = true;
            PageContent.Visibility = Visibility.Visible;
            PlaybackChanged?.Invoke();
            restore();
        };
        PlayerHost.Child = player;
        PlaybackChanged?.Invoke();
    }

    private void ReturnClick(object sender, RoutedEventArgs e) => Back();
    internal void Back()
    {
        if (Player is { } player) { player.Close(); return; }
        if (ManageMenu.IsOpen) { ManageMenu.IsOpen = false; Manage.Focus(); return; }
        if (Groups.IsDropDownOpen) { Groups.IsDropDownOpen = false; return; }
        if (Editor.IsVisible)
        {
            Display(GuidePage.IsVisible);
            (GuidePage.IsVisible ? NewSource : sources.Count > 0 ? Manage : Start).Focus();
            return;
        }
        if (GuidePage.IsVisible)
        {
            if (sources.Count > 0) { Display(); GuideToggle.Focus(); }
            else home?.Invoke();
            return;
        }
        if (Cinema.IsVisible) { Cinema.Back(); return; }
        if (history.Count == 0)
        {
            if (HasCinema) ShowCinema();
            else home?.Invoke();
            return;
        }
        var last = history.Pop();
        site = last.site;
        Load(last.link, last.name, last.filter, last.group, last.index);
    }

    private void ReloadClick(object sender, RoutedEventArgs e) => Refresh();
    internal void Refresh()
    {
        if (PageContent.IsEnabled && GuidePage.IsVisible) { LoadGuide(); return; }
        if (PageContent.IsEnabled && Cinema.IsVisible) { Cinema.Refresh(); return; }
        if (!PageContent.IsEnabled || pending != null) return;
        if (page != null) Load(page, Title.Text, Search.Text, ActiveGroup ?? retryGroup, Entries.SelectedIndex, checkLinks: true);
        else Open(live);
    }

    private void DismissOverlay(object sender, MouseButtonEventArgs e) => Back();

    private void MenuKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Back();
    }

    private void ManageClick(object sender, RoutedEventArgs e)
    {
        if (Sources.SelectedItem is not OnlineSubscription selected) return;
        Replace.Visibility = VisibleIf(selected.Playlist != null);
        UpdateSource.Visibility = VisibleIf(selected.Playlist == null);
        Edit.Content = selected.Playlist == null ? "编辑来源…" : "重命名…";
        ManageMenu.IsOpen = true;
        (selected.Playlist == null ? UpdateSource : Replace).Focus();
    }

    private void UpdateClick(object sender, RoutedEventArgs e)
    {
        ManageMenu.IsOpen = false;
        SelectSource(checkLinks: true);
    }

    private void RemoveSourceClick(object sender, RoutedEventArgs e)
    {
        EditSource(Sources.SelectedIndex);
        RemoveClick(sender, e);
    }

    private void NewClick(object sender, RoutedEventArgs e) => EditSource(-1);
    private void EditClick(object sender, RoutedEventArgs e) => EditSource(Sources.SelectedIndex);
    private void EditSource(int index)
    {
        ManageMenu.IsOpen = false;
        editIndex = index;
        var previous = index < 0 ? null : sources[index];
        LabelBox.Text = previous?.Name ?? "";
        Address.Text = previous?.Playlist == null ? previous?.Url.AbsoluteUri ?? "" : "";
        SetImport(previous?.Playlist);
        confirmRemove = false;
        Guide.Visibility = NameField.Visibility = SourceField.Visibility = ImportHint.Visibility = Save.Visibility = Visibility.Visible;
        Remove.Content = "移除来源";
        Remove.Visibility = VisibleIf(index >= 0);
        EditTitle.Text = previous == null ? "添加来源" : "编辑来源";
        Save.Content = previous == null ? "添加" : "保存";
        Error.Text = "";
        PageContent.IsEnabled = false;
        Editor.Visibility = Visibility.Visible;
        LabelBox.Focus();
    }

    private void SetImport(string? text)
    {
        imported = text;
        SourceKind.Text = text == null ? "订阅或播放地址" : "本地片单";
        Address.Visibility = VisibleIf(text == null);
        ImportedInfo.Visibility = VisibleIf(text != null);
        Guide.Text = text != null ? "在本机保存 M3U 片单副本。" : live ? "使用 HTTP 或 HTTPS 的 M3U 频道列表或 M3U8 直播地址。" :
            "使用 HTTP 或 HTTPS 的 MP4、M3U8、M3U 片单或 TVBox Type 1 JSON 地址。";
        ImportHint.Text = text == null ? "请使用有权观看的来源。地址仅保存在本机，订阅中的插件不会运行。"
            : "保存后会在这台电脑上保留片单副本。原文件有更新时，请重新导入。";
    }

    private void ImportClick(object sender, RoutedEventArgs e)
    {
        ManageMenu.IsOpen = false;
        var open = new OpenFileDialog { Title = "选择本地片单", Filter = "M3U 片单|*.m3u;*.m3u8", CheckFileExists = true };
        if (open.ShowDialog(Window.GetWindow(this)) != true) return;
        if (!Editor.IsVisible) EditSource(sender == Replace ? Sources.SelectedIndex : -1);
        ImportFile(open.FileName);
    }

    internal void ImportFile(string path)
    {
        try
        {
            string text = OnlineSubscriptions.ReadPlaylist(path);
            int count = OnlineFeed.Imported(text, live, CancellationToken.None).Count;
            var name = Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrWhiteSpace(LabelBox.Text))
                LabelBox.Text = name.Length <= 48 ? name : name.Substring(0, char.IsHighSurrogate(name[47]) ? 47 : 48);
            SetImport(text);
            SourceKind.Text = live ? $"本地片单 · {count} 个频道" : $"本地片单 · {count} 项";
            Error.Text = "";
        }
        catch (Exception ex) when (OnlineSubscriptions.IsStorageError(ex))
        {
            Error.Text = ex is InvalidDataException ? ex.Message : "无法读取片单，请选择本机上的 UTF-8 格式 M3U 文件。";
        }
    }

    private void SaveClick(object sender, RoutedEventArgs e)
    {
        var name = LabelBox.Text.Trim();
        OnlineSubscription source;
        if (imported != null)
        {
            if (name.Length == 0) { Error.Text = "请填写片单名称。"; LabelBox.Focus(); return; }
            try { source = OnlineSubscription.Import(name, imported, live); }
            catch (InvalidDataException ex) { Error.Text = ex.Message; return; }
        }
        else
        {
            var link = OnlineFeed.ValidUrl(Address.Text.Trim());
            if (link == null)
            {
                Error.Text = "请填写有效的 HTTP 或 HTTPS 地址。";
                Address.Focus();
                return;
            }
            source = new OnlineSubscription(name.Length == 0 ? link.Host : name, link);
        }
        var list = new List<OnlineSubscription>(sources);
        if (editIndex >= 0) list[editIndex] = source;
        else list.Add(source);
        SaveList(list, list.IndexOf(source));
    }

    private void RemoveClick(object sender, RoutedEventArgs e)
    {
        if (editIndex < 0) return;
        if (!confirmRemove)
        {
            EditTitle.Text = "移除「" + sources[editIndex].Name + "」？";
            Guide.Visibility = NameField.Visibility = SourceField.Visibility = ImportHint.Visibility = Save.Visibility = Visibility.Collapsed;
            Error.Text = sources[editIndex].Playlist == null
                ? "将从这台电脑移除此来源及订阅地址。"
                : "将移除此片单的本机副本，原文件会保留。";
            Remove.Content = "确认移除";
            confirmRemove = true;
            Cancel.Focus();
            return;
        }
        var list = new List<OnlineSubscription>(sources);
        list.RemoveAt(editIndex);
        SaveList(list, editIndex);
    }

    private void SaveList(List<OnlineSubscription> list, int index)
    {
        if (storage == null) return;
        try { storage.Save(list); }
        catch (Exception ex) when (OnlineSubscriptions.IsStorageError(ex))
        {
            Error.Text = ex is InvalidDataException ? ex.Message : "无法保存订阅，请检查本机文件权限。";
            return;
        }
        bool hadCinema = HasCinema;
        sources = list;
        // Forget removed sources even when the last compatible subscription
        // was deleted and the cinema home will no longer be opened.
        if (hadCinema) _ = new CinemaCollection(folder, sources.Where(VodSite.Eligible));
        if (!hadCinema && HasCinema) ShowCinema();
        else Bind(index);
    }
}
