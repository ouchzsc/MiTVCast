using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace MiTVCast;

public partial class OnlineShelf : UserControl
{
    private string folder = "";
    private Action? home;
    private OnlineSubscriptions? storage;
    private List<OnlineSubscription> sources = new();
    private IReadOnlyList<OnlineEntry> items = Array.Empty<OnlineEntry>();
    private readonly Stack<(Uri link, string name, string filter, string? group, int index, Uri? site)> history = new();
    private CancellationTokenSource? pending;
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
    }

    private async void Load(Uri link, string name, string query = "", string? group = null, int index = 0)
    {
        CancelRequest();
        using var request = new CancellationTokenSource();
        pending = request;
        page = link;
        Title.Text = name;
        ReturnButton.Content = history.Count == 0 ? "‹  选择设备" : "‹  上一级";
        SiteSearch.Visibility = VisibleIf(site != null);
        SiteSearch.IsEnabled = false;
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
            var result = await OnlineFeed.LoadAsync(link, live, request.Token);
            if (pending != request) return;
            items = result;
            var groups = items.Select(i => i.Group).Where(s => s.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            updating = true;
            GroupHeading.Visibility = Groups.Visibility = VisibleIf(groups.Count > 0);
            groups.Insert(0, "全部");
            Groups.ItemsSource = groups;
            Groups.SelectedIndex = group == null ? 0 : Math.Max(0, groups.IndexOf(group));
            updating = false;
            Filter(index);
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

    private void Filter(int index)
    {
        string query = Search.Text.Trim();
        var group = ActiveGroup;
        var matches = items.Where(i => (group == null || string.Equals(group, i.Group, StringComparison.OrdinalIgnoreCase)) &&
            i.Title.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
        Entries.ItemsSource = matches;
        Count.Text = live ? $"{matches.Length} 个频道" : $"共 {matches.Length} 项";
        ShowStatus(matches.Length == 0 ? "没有匹配的内容，换个关键词或分组试试。" : "");
        if (matches.Length > 0)
        {
            Entries.SelectedIndex = Math.Min(Math.Max(0, index), matches.Length - 1);
            Entries.ScrollIntoView(Entries.SelectedItem);
        }
        if (site != null) SiteSearch.IsEnabled = query.Length > 0;
    }

    private void EntryClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: OnlineEntry entry }) Activate(entry);
    }

    private void ListKey(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space) || Entries.SelectedItem is not OnlineEntry entry) return;
        e.Handled = true;
        Activate(entry);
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
        if (page != null) Load(page, Title.Text, Search.Text, ActiveGroup, Entries.SelectedIndex);
        else Open(live);
    }

    private void NewClick(object sender, RoutedEventArgs e) => EditSource(-1);
    private void EditClick(object sender, RoutedEventArgs e) => EditSource(Sources.SelectedIndex);
    private void EditSource(int index)
    {
        editIndex = index;
        var previous = index < 0 ? null : sources[index];
        LabelBox.Text = previous?.Name ?? "";
        Address.Text = previous?.Url.AbsoluteUri ?? "";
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

    private void SaveClick(object sender, RoutedEventArgs e)
    {
        var link = OnlineFeed.ValidUrl(Address.Text.Trim());
        if (link == null)
        {
            Error.Text = "请填写有效的 HTTP 或 HTTPS 地址。";
            Address.Focus();
            return;
        }
        var name = LabelBox.Text.Trim();
        if (name.Length == 0) name = link.Host;
        var source = new OnlineSubscription(name, link);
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
