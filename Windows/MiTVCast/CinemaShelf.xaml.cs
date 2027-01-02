using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MiTVCast;

internal partial class CinemaShelf : UserControl
{
    internal event Action? Return, Manage, Share;
    internal event Action<OnlineEntry>? Cast;
    internal Func<Uri, CancellationToken, Task<byte[]>>? Fetch { get; set; }
    private OnlineSubscription[] sources = Array.Empty<OnlineSubscription>();
    private CinemaCollection library = null!;
    private CinemaCatalog? browser;
    private CinemaQuery? query;
    private CancellationTokenSource? homeRequest, resultsRequest;
    private string tab = "";
    private bool updating, more, retry;
    private static readonly string[] Sections = { "电影", "电视剧", "动漫", "综艺", "短剧", "纪录片" };
    private static readonly string[] Areas = { "全部地区", "中国大陆", "中国香港", "中国台湾", "美国", "韩国", "日本",
        "英国", "法国", "德国", "泰国", "印度", "加拿大" };

    public CinemaShelf()
    {
        InitializeComponent();
        preview.Tick += Highlight;
        Area.ItemsSource = Areas;
        int year = DateTime.Now.Year;
        Year.ItemsSource = new[] { "全部年份" }.Concat(Enumerable.Range(1895, year - 1894).Reverse().Select(y => $"{y} 年"));
        Sort.ItemsSource = new[] { "年份从新到旧", "最近更新" };
    }

    private static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    internal void Open(string directory, OnlineSubscription[] eligible)
    {
        sources = eligible;
        library = new CinemaCollection(directory, eligible);
        Visibility = Visibility.Visible;
        images = new CinemaImages(directory);
        Reset();
    }

    private static void Stop(ref CancellationTokenSource? request)
    {
        var previous = request;
        request = null;
        previous?.Cancel();
        previous?.Dispose();
    }

    internal void Close()
    {
        Settings.IsOpen = ExtraMenu.IsOpen = false;
        SourceChoices.Children.Clear();
        ResetContent();
        Visibility = Visibility.Collapsed;
        sources = Array.Empty<OnlineSubscription>();
        browser = null;
        library = null!;
        images = null!;
    }

    private void ResetContent()
    {
        preview.Stop();
        hovering = null;
        Stop(ref homeRequest);
        Stop(ref resultsRequest);
        Stop(ref pictures);
        ClearDetail();
        cards.Clear();
        query = null;
        Shelves.Items.Clear();
        Showcase.Content = ContinueRow.Content = null;
        Showcase.Visibility = ContinueRow.Visibility = Visibility.Collapsed;
        Results.ItemsSource = Recent.ItemsSource = Favorites.ItemsSource = null;
        Keyword.Clear();
        Home.ScrollToTop();
        tab = "";
    }

    private void Reset()
    {
        ResetContent();
        var enabled = sources.Where(library.Enabled).ToArray();
        browser = enabled.Length > 0 ? new CinemaCatalog(enabled, Fetch) : null;
        pictures = new CancellationTokenSource();
        NoSources.Visibility = Show(browser == null);
        Nav.IsEnabled = SearchButton.IsEnabled = browser != null;
        Change("首页");
        RefreshSaved();
        if (browser != null) LoadHome(browser);
    }

    private async void LoadHome(CinemaCatalog catalog)
    {
        homeRequest = new CancellationTokenSource();
        var token = homeRequest.Token;
        bool failed = false;
        HomeFooter.Visibility = Visibility.Visible;
        HomeFooter.Margin = new Thickness(0, 90, 0, 0);
        HomeInfo.Text = "正在读取片库…";
        RetryHome.Visibility = ManageHome.Visibility = Visibility.Collapsed;
        foreach (string section in Sections)
        {
            try
            {
                var page = await catalog.HomeAsync(section, token);
                if (token.IsCancellationRequested) return;
                failed |= page.Failed > 0;
                if (page.Items.Count == 0) continue;
                var illustrated = page.Items.Where(t => t.Poster != null && t.Overview.Length >= 20).Take(18).ToList();
                var items = (illustrated.Count >= 6 ? illustrated : page.Items).Take(18)
                    .Select(t => new Card(t, library)).ToList();
                if (Showcase.Content == null)
                    Feature(items.FirstOrDefault(c => c.Item.Poster != null && c.Item.Overview.Length >= 20) ?? items[0]);
                Shelves.Items.Add(new Rail(section, items));
                HomeInfo.Text = "正在加载更多栏目…";
                HomeFooter.Margin = new Thickness(0, 20, 0, 0);
            }
            catch (Exception)
            {
                if (token.IsCancellationRequested) return;
                failed = true;
            }
        }
        HomeFooter.Visibility = Show(Shelves.Items.Count == 0 || failed);
        HomeInfo.Text = Shelves.Items.Count == 0 ? "未能读取影视栏目" : "部分栏目或来源未能加载";
        RetryHome.Visibility = ManageHome.Visibility = Visibility.Visible;
    }

    private void Change(string next)
    {
        Stop(ref resultsRequest);
        tab = next;
        query = null;
        more = retry = false;
        Results.ItemsSource = null;
        Keyword.Clear();
        ExtraMenu.IsOpen = false;
        bool extra = tab is "纪录片" or "体育";
        Extra.Content = (extra ? tab : "更多") + " ﹀";
        foreach (var button in Nav.Children.OfType<Button>())
            button.Tag = (button == Extra ? extra : button.Content as string == tab) ? "selected" : "";
        SearchButton.Foreground = tab == "搜索" ? (Brush)FindResource("Sea") : Brushes.White;
        string back = tab == "首页" ? "返回选择设备" : "返回影视首页";
        AutomationProperties.SetName(GoBack, back);
        GoBack.ToolTip = back + "  Esc";
        Home.Visibility = Show(browser != null && tab == "首页");
        Mine.Visibility = Show(browser != null && tab == "我的");
        Explore.Visibility = Show(browser != null && tab is not ("首页" or "我的"));
        if (browser == null) return;
        if (tab == "首页") { QueuePictures(); return; }
        if (tab == "我的") { RefreshSaved(); Mine.ScrollToTop(); return; }
        SearchPanel.Visibility = Show(tab == "搜索");
        Filters.Visibility = Show(tab != "搜索");
        Footer.Visibility = Partial.Visibility = Visibility.Collapsed;
        if (tab == "搜索") { Keyword.Focus(); return; }
        updating = true;
        Genre.ItemsSource = new[] { "全部类型" };
        Genre.SelectedIndex = Area.SelectedIndex = Year.SelectedIndex = 0;
        Sort.SelectedIndex = tab == "体育" ? 1 : 0;
        updating = false;
        LoadResults(true);
    }

    private static string Choice(ComboBox box) => box.SelectedIndex <= 0 ? "" : (string)box.SelectedItem;

    private async void LoadResults(bool reset)
    {
        if (browser is not { } catalog || tab is "首页" or "我的" || tab == "搜索" && !Submit.IsEnabled && reset) return;
        if (!reset && (resultsRequest != null || query == null)) return;
        Stop(ref resultsRequest);
        resultsRequest = new CancellationTokenSource();
        var token = resultsRequest.Token;
        Footer.Visibility = Visibility.Visible;
        ResultInfo.Text = "正在读取…";
        LoadMore.Visibility = Visibility.Collapsed;
        more = retry = false;
        try
        {
            if (reset)
            {
                Results.ItemsSource = null;
                Partial.Visibility = Visibility.Collapsed;
                if (tab == "搜索") query = catalog.Query("", "", null, "", true, Keyword.Text.Trim());
                else
                {
                    int? year = Year.SelectedIndex > 0 ? DateTime.Now.Year + 1 - Year.SelectedIndex : null;
                    Sort.Visibility = Show(year == null);
                    ByUpdate.Visibility = Show(year.HasValue);
                    query = catalog.Query(tab, Choice(Genre), year, Choice(Area), year.HasValue || Sort.SelectedIndex == 1, "");
                    if (Genre.Items.Count <= 1)
                    {
                        var genres = await catalog.GenresAsync(tab, token);
                        if (token.IsCancellationRequested) return;
                        updating = true;
                        Genre.ItemsSource = new[] { "全部类型" }.Concat(genres).ToList();
                        Genre.SelectedIndex = 0;
                        updating = false;
                    }
                }
            }
            var page = await catalog.NextAsync(query!, token);
            if (token.IsCancellationRequested) return;
            var previous = (Results.SelectedItem as Card)?.Item.Id;
            var matches = page.Items.Select(t => new Card(t, library)).ToList();
            Results.ItemsSource = matches;
            if (previous != null) Results.SelectedItem = matches.FirstOrDefault(c => c.Item.Id == previous);
            more = page.HasMore;
            Partial.Visibility = Show(page.Failed > 0);
            bool empty = matches.Count == 0;
            Footer.Visibility = Show(empty || more);
            ResultInfo.Text = empty && !more ? "没有匹配的影片" : "";
            LoadMore.Content = empty ? "这批没有匹配的影片，继续查找" : "加载更多";
            LoadMore.Visibility = Show(more);
            QueuePictures();
        }
        catch (Exception)
        {
            if (token.IsCancellationRequested) return;
            ResultInfo.Text = "读取失败，请检查来源或网络。";
            LoadMore.Content = "重试";
            LoadMore.Visibility = Visibility.Visible;
            retry = true;
        }
        finally
        {
            if (!token.IsCancellationRequested) Stop(ref resultsRequest);
        }
    }

    private void ResultsScroll(object sender, ScrollChangedEventArgs e)
    {
        if (tab != "搜索" && more && e.VerticalChange > 0 && e.ExtentHeight - e.ViewportHeight - e.VerticalOffset < 100)
            LoadResults(false);
    }

    private void MoreClick(object sender, RoutedEventArgs e) => LoadResults(retry && Results.Items.Count == 0);

    private void FilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updating && tab.Length > 0 && tab != "搜索") LoadResults(true);
    }

    private void ResultKey(object sender, KeyEventArgs e)
    {
        if (OnlineGrid.Navigate(Results, e.Key)) { e.Handled = true; return; }
        if (e.OriginalSource is not Button && e.Key is Key.Enter or Key.Space && Results.SelectedItem is Card card)
        {
            e.Handled = true;
            OpenDetail(card.Item, false, Results);
        }
    }

    private void TabClick(object sender, RoutedEventArgs e)
    {
        ExtraMenu.IsOpen = false;
        if (sender is Button { Content: string name } && tab != name) Change(name);
    }

    private void ExtraClick(object sender, RoutedEventArgs e)
    {
        ExtraMenu.IsOpen = true;
        Documentary.Focus();
    }

    private void FindClick(object sender, RoutedEventArgs e) => Change("搜索");
    private void ShareClick(object sender, RoutedEventArgs e) => Share?.Invoke();
    private void ReturnClick(object sender, RoutedEventArgs e) => Back();
    private void ReloadHome(object sender, RoutedEventArgs e) { Settings.IsOpen = false; Reset(); }
    private void ManageClick(object sender, RoutedEventArgs e) { Settings.IsOpen = false; Manage?.Invoke(); }
    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        Submit.IsEnabled = !string.IsNullOrWhiteSpace(Keyword.Text);
        SearchHint.Visibility = Show(Keyword.Text.Length == 0);
        Clear.Visibility = Show(Keyword.Text.Length > 0);
    }

    private void SearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        LoadResults(true);
    }

    private void DoSearch(object sender, RoutedEventArgs e) => LoadResults(true);
    private void ClearSearch(object sender, RoutedEventArgs e) => Change("搜索");

    private void SettingsClick(object sender, RoutedEventArgs e)
    {
        SourceChoices.Children.Clear();
        foreach (var source in sources)
        {
            var choice = new CheckBox
            {
                Content = new TextBlock { Text = source.Name, Foreground = Brushes.White, ToolTip = source.Name, MaxWidth = 172,
                    TextTrimming = TextTrimming.CharacterEllipsis },
                Margin = new Thickness(10, 7, 4, 7), VerticalContentAlignment = VerticalAlignment.Center,
                IsChecked = library.Enabled(source), Cursor = Cursors.Hand
            };
            AutomationProperties.SetName(choice, source.Name);
            choice.Click += (_, _) => { library.Toggle(source); Reset(); };
            SourceChoices.Children.Add(choice);
        }
        Settings.IsOpen = true;
        ManageButton.Focus();
    }

    private void MenuKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; Back(); }
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && !Detail.IsVisible)
        {
            e.Handled = true;
            if (tab != "搜索") Change("搜索");
            else { Keyword.Focus(); Keyword.SelectAll(); }
        }
    }

    internal void Back()
    {
        if (Settings.IsOpen) { Settings.IsOpen = false; SettingsButton.Focus(); return; }
        if (ExtraMenu.IsOpen) { ExtraMenu.IsOpen = false; Extra.Focus(); return; }
        foreach (var box in new[] { Lines, Pages, Genre, Area, Year, Sort })
            if (box.IsDropDownOpen) { box.IsDropDownOpen = false; return; }
        if (Detail.IsVisible) { ClearDetail(); QueuePictures(); return; }
        if (tab != "首页") { Change("首页"); return; }
        Return?.Invoke();
    }

    internal void Refresh()
    {
        if (detailTitle != null) OpenDetail(detailTitle, false, previousFocus);
        else if (tab == "首页") Reset();
        else if (tab == "我的") RefreshSaved();
        else LoadResults(true);
    }
}
