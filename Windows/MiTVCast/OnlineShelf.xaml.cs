using System.IO;
using System.Windows;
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

    public OnlineShelf() => InitializeComponent();

    internal void Configure(string directory, Action returnHome)
    {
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
        EmptyTitle.Text = live ? "暂无频道" : "暂无影片";
        Guide.Text = live ? "支持 M3U 频道列表或 M3U8 直播地址。" :
            "支持 MP4、M3U8、M3U 片单或可直接播放的 TVBox Type 1 接口。";
        Hint.Text = Guide.Text;
        storage = new OnlineSubscriptions(folder, live);
        try { sources = storage.Read(); }
        catch (Exception error) when (OnlineSubscriptions.IsStorageError(error))
        {
            EmptyTitle.Text = "无法读取订阅";
            Hint.Text = "请确认正在使用保存订阅的 Windows 账户，并检查本机文件权限。";
            Start.Visibility = Visibility.Collapsed;
            Empty.Visibility = Visibility.Visible;
            ReturnButton.Content = "‹  选择设备";
            return;
        }
        Start.Visibility = Visibility.Visible;
        Bind(0);
    }

    internal void Leave()
    {
        CancelRequest();
        history.Clear();
        storage = null;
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

    private void Display()
    {
        imported = null;
        Editor.Visibility = Visibility.Collapsed;
        Address.Clear();
        LabelBox.Clear();
        Empty.Visibility = VisibleIf(sources.Count == 0);
        Browser.Visibility = Tools.Visibility = VisibleIf(sources.Count > 0);
        ReturnButton.Content = history.Count == 0 ? "‹  选择设备" : "‹  上一级";
    }

    private static Visibility VisibleIf(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    private void SourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updating) SelectSource();
    }

    private void SelectSource()
    {
        history.Clear();
        page = site = null;
        CancelRequest();
        if (Sources.SelectedItem is OnlineSubscription source) Load(source.Url, source.Name);
        else
        {
            items = Array.Empty<OnlineEntry>();
            Entries.ItemsSource = null;
            if (IsVisible) Start.Focus();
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
        HealthStatus.Text = "";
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
        ReturnButton.Content = history.Count == 0 ? "‹  选择设备" : "‹  上一级";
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
        GroupHeading.Visibility = Groups.Visibility = Visibility.Collapsed;
        Count.Text = "";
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
            items = result;
            retryGroup = null;
            var groups = items.Select(i => i.Group).Where(s => s.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            updating = true;
            GroupHeading.Visibility = Groups.Visibility = VisibleIf(groups.Count > 0);
            groups.Insert(0, "全部");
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
                ShowStatus(ex is InvalidDataException ? ex.Message : "读取失败，请检查订阅地址或网络。", true);
        }
        finally
        {
            if (pending == request)
            {
                pending = null;
                Reload.IsEnabled = true;
                Search.IsEnabled = items.Count > 0 || site != null;
                SiteSearch.IsEnabled = site != null;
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
            var progress = !finished ? $"正在检查 {completed}/{links.Length}" :
                completed < links.Length ? $"已检查 {completed}/{links.Length}" : "检查完成";
            HealthStatus.Text = suppressed == 0 ? progress : $"{progress} · 已隐藏 {suppressed} 项";
            HealthStatus.Visibility = Visibility.Visible;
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
    private void HiddenChanged(object sender, RoutedEventArgs e)
    {
        if (hidden.Count > 0) Filter(0);
    }

    private void ShowStatus(string message, bool retry = false)
    {
        Status.Text = message;
        Notice.Visibility = VisibleIf(message.Length > 0);
        Retry.Visibility = VisibleIf(retry);
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (!updating && items.Count > 0) Filter(0);
    }

    private string? ActiveGroup => Groups.SelectedIndex > 0 ? Groups.SelectedItem as string : null;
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
        history.Push((page, Title.Text, "", ActiveGroup, 0, site));
        Load(link, "搜索 · " + keyword);
    }

    private void Filter(int index, bool preserveSelection = false)
    {
        string query = Search.Text.Trim();
        var group = ActiveGroup;
        bool showHidden = ShowHidden.IsChecked == true;
        var selected = preserveSelection ? Entries.SelectedItem as OnlineEntry : null;
        var matches = items.Where(i => IsHidden(i) == showHidden &&
            (group == null || string.Equals(group, i.Group, StringComparison.OrdinalIgnoreCase)) &&
            i.Title.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
        Entries.ItemsSource = matches;
        Count.Text = live ? $"{matches.Length} 个频道" : $"共 {matches.Length} 项";
        ShowStatus(matches.Length > 0 ? "" : !showHidden && hidden.Count > 0
            ? "当前没有可显示的内容，可查看已隐藏的条目或再次刷新。" : "没有匹配的内容，换个关键词或分组试试。");
        if (matches.Length > 0)
        {
            if (selected != null && matches.Contains(selected)) Entries.SelectedItem = selected;
            else Entries.SelectedIndex = Math.Min(Math.Max(0, index), matches.Length - 1);
            if (!preserveSelection) Entries.ScrollIntoView(Entries.SelectedItem);
        }
        if (site != null) SiteSearch.IsEnabled = query.Length > 0;
    }

    private void EntryClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: OnlineEntry entry }) Activate(entry);
    }

    private void CastClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: OnlineEntry entry }) RequestCast(entry);
    }

    internal bool CanCast(OnlineEntry entry) => IsVisible && page != null && pending == null &&
        !entry.IsFolder && !entry.IsSite && Entries.Items.Contains(entry);

    private void RequestCast(OnlineEntry entry)
    {
        if (!CanCast(entry)) return;
        Entries.SelectedItem = entry;
        CastRequested?.Invoke(entry, live);
    }

    private void ListKey(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is Button || e.Key is not (Key.Enter or Key.Space) ||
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
            if (item.IsSite) site = item.Url;
            Load(item.Url, item.Title);
            return;
        }

        var player = live ? new OnlinePlayer(item, Entries.Items.Cast<OnlineEntry>().Where(i => !i.IsFolder).ToArray()) :
            new OnlinePlayer(item.Url, item.Title, false);
        player.Owner = Window.GetWindow(this);
        player.ShowDialog();
        if (player.CurrentChannel is { } tuned && Entries.Items.Contains(tuned))
        {
            Entries.SelectedItem = tuned;
            Entries.ScrollIntoView(tuned);
        }
        if (IsVisible) Entries.Focus();
    }

    private void ReturnClick(object sender, RoutedEventArgs e) => Back();
    internal void Back()
    {
        if (Editor.Visibility == Visibility.Visible) { Display(); return; }
        if (history.Count == 0) { home?.Invoke(); return; }
        var last = history.Pop();
        site = last.site;
        Load(last.link, last.name, last.filter, last.group, last.index);
    }

    private void ReloadClick(object sender, RoutedEventArgs e) => Refresh();
    internal void Refresh()
    {
        if (Editor.Visibility == Visibility.Visible || pending != null) return;
        if (page != null) Load(page, Title.Text, Search.Text, ActiveGroup ?? retryGroup, Entries.SelectedIndex, checkLinks: true);
        else Open(live);
    }

    private void NewClick(object sender, RoutedEventArgs e) => EditSource(-1);
    private void EditClick(object sender, RoutedEventArgs e) => EditSource(Sources.SelectedIndex);
    private void EditSource(int index)
    {
        editIndex = index;
        var previous = index < 0 ? null : sources[index];
        LabelBox.Text = previous?.Name ?? "";
        Address.Text = previous?.Playlist == null ? previous?.Url.AbsoluteUri ?? "" : "";
        SetImport(previous?.Playlist);
        confirmRemove = false;
        Remove.Content = "移除订阅";
        Remove.Visibility = VisibleIf(index >= 0);
        EditTitle.Text = previous == null ? "添加订阅" : "编辑订阅";
        Error.Text = "";
        ReturnButton.Content = "‹  返回";
        Empty.Visibility = Browser.Visibility = Tools.Visibility = Visibility.Collapsed;
        Editor.Visibility = Visibility.Visible;
        LabelBox.Focus();
    }

    private void SetImport(string? text)
    {
        imported = text;
        SourceKind.Text = text == null ? "订阅或播放地址" : "本地片单";
        Address.Visibility = VisibleIf(text == null);
        ImportPlaylist.Content = text == null ? "导入本地 M3U" : "更换片单";
        ImportHint.Text = text == null ? "请只添加可信的 HTTP 或 HTTPS 地址，订阅仅保存在这台电脑。"
            : "保存后会在这台电脑上保留片单副本。原文件有更新时，请重新导入。";
    }

    private void ImportClick(object sender, RoutedEventArgs e)
    {
        var open = new OpenFileDialog { Title = "选择本地片单", Filter = "M3U 片单|*.m3u;*.m3u8", CheckFileExists = true };
        if (open.ShowDialog(Window.GetWindow(this)) == true) ImportFile(open.FileName);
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
            Error.Text = "仅从这台电脑移除此订阅，再点一次确认。";
            Remove.Content = "确认移除";
            confirmRemove = true;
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
        sources = list;
        Bind(index);
    }
}
