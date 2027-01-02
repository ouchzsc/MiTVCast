using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace MiTVCast.Tests;

internal static class CinemaShelfTests
{
    internal static async Task RunAsync(string folder, Action<bool, string> check)
    {
        var directory = Directory.CreateDirectory(Path.Combine(folder, Guid.NewGuid().ToString("N"))).FullName;
        var sources = new[]
        {
            new OnlineSubscription("第一来源", new Uri("https://cinema-a.example/api.php/provide/vod/?key=private")),
            new OnlineSubscription("第二来源", new Uri("https://cinema-b.example/api.php/provide/vod/"))
        };
        new OnlineSubscriptions(directory, false).Save(sources);
        var legacy = Path.Combine(directory, "vod-share.bin");
        File.WriteAllBytes(legacy, new byte[] { 1, 2, 3 });
        var window = new MainWindow(_ => Task.FromResult(Array.Empty<Renderer>()), Path.Combine(directory, "share.json"), "书房电脑")
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
            ShowInTaskbar = false, ShowActivated = false
        };
        var shelf = window.Channels;
        check(!File.Exists(legacy) && new OnlineSubscriptions(directory, false).Read().Count == 2,
            "Migration removes only the obsolete reader grants");
        var page = shelf.Cinema;
        int year = DateTime.Now.Year;
        var data = new System.Web.Script.Serialization.JavaScriptSerializer();
        var directoryData = Encoding.UTF8.GetBytes(data.Serialize(new { @class = new[] {
            new { type_id = 10, type_name = "剧情片" }, new { type_id = 20, type_name = "国产剧" } } }));
        string labels = string.Join("#", Enumerable.Range(1, 44).Select(i => $"第{i}集$https://video.example/{i}.mp4?ticket=secret"));
        byte[] Listing(int category, int release) => Encoding.UTF8.GetBytes(data.Serialize(new
        {
            pagecount = 1,
            list = Enumerable.Range(1, 20).Select(i => new {
                type_id = category, type_name = category == 10 ? "剧情片" : "国产剧", vod_id = i,
                vod_name = $"海岸来信 {i}", vod_remarks = "更新至第44集", vod_area = "中国大陆",
                vod_year = release, vod_douban_score = "8.3", vod_actor = "陈晓,李明", vod_director = "王文",
                vod_content = "在一座沿海小城，一封迟到的来信让多年未见的朋友们重新聚首。"
            }).ToArray()
        }));
        page.Fetch = (url, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (OnlineFeed.Parameter(url, "ac") == "list") return Task.FromResult(directoryData);
            int category = OnlineFeed.Parameter(url, "t") == "20" ? 20 : 10;
            return Task.FromResult(Listing(category, int.TryParse(OnlineFeed.Parameter(url, "year"), out int y) ? y : year));
        };
        int detailReads = 0;
        page.ReadEpisodes = (url, token) =>
        {
            detailReads++;
            string body = data.Serialize(new { list = new[] { new {
                vod_id = OnlineFeed.Parameter(url, "ids"), vod_name = "海岸来信", vod_play_url = labels
            } } });
            return Task.FromResult(OnlineFeed.Parse(url, body, false, token, cinemaDetail: true));
        };
        void Layout() => window.Dispatcher.Invoke(window.UpdateLayout, DispatcherPriority.Background);
        void Click(Button b) { b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Layout(); }
        void Capture(string name) => DeviceHomeTests.Capture((FrameworkElement)VisualTreeHelper.GetChild(window, 0),
            Path.Combine(folder, "cinema-" + name + ".jpg"));
        Button Find(DependencyObject root, string prefix) => DeviceHomeTests.Descendants<Button>(root)
            .First(b => b.IsVisible && AutomationProperties.GetName(b).StartsWith(prefix, StringComparison.Ordinal));
        async Task Wait(Func<bool> ready)
        {
            for (int i = 0; i < 150 && !ready(); i++) await Task.Delay(20);
            if (!ready()) throw new TimeoutException("Cinema shelf did not reach the expected state");
            Layout();
        }
        try
        {
            window.Show();
            Layout();
            Click(DeviceHomeTests.Descendants<Button>(window.DeviceList)
                .Single(b => b.DataContext is HomeDevice device && device.Key == "vod"));
            await Wait(() => page.Shelves.Items.Count == 2);
            check(page.Showcase.IsVisible && page.SettingsButton.IsVisible && !shelf.Browser.IsVisible && detailReads == 0,
                "cinema starts with separate movie and series rails, settings and no episode requests");
            Capture("home");
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            Click(page.MovieTab);
            await Wait(() => page.Results.Items.Count == 20);
            check(page.Sort.SelectedIndex == 0 && page.Genre.Items.Count == 2 &&
                DeviceHomeTests.Descendants<OnlineGrid>(page.Results).Single().Children.Count < 20,
                "movie results use the year order and virtualized poster grid");
            page.Area.SelectedIndex = 1;
            page.Year.SelectedIndex = 2;
            await Wait(() => page.Results.Items.Count == 20 && page.ByUpdate.IsVisible);
            check(page.Year.SelectedItem as string == $"{year - 1} 年", "year list descends and selecting a year uses recent updates");
            Capture("results");
            Click(page.SearchButton);
            page.Keyword.Text = "海岸来信 1";
            check(page.Results.Items.Count == 0, "typing a multi-source search does not submit it");
            Click(page.Submit);
            await Wait(() => page.Results.Items.Count == 11);
            Click(Find(page.Results, "海岸来信 1"));
            await Wait(() => page.Lines.Items.Count == 2);
            check(page.Pages.Items.Count == 2 && page.Episodes.Children.Count == 40 && detailReads == 2,
                "single merged title exposes both sources with forty episodes per page");
            page.Lines.SelectedIndex = 1;
            page.Pages.SelectedIndex = 1;
            Layout();
            Capture("detail");
            var cast = Find(page.Episodes, "投电视 · 第42集");
            var entry = (OnlineEntry)cast.DataContext;
            check(shelf.CanCast(entry) && entry.Url.AbsolutePath == "/42.mp4" && entry.PlaybackTitle.Contains("第42集"),
                "selected episode supplies the TV and local player title and address");
            Click(cast);
            check(window.DialogShade.IsVisible && window.DialogTitle.Text.Contains("未找到"), "TV action enters existing picker");
            Click(window.Dismiss);
            // Close synchronously before WPF loads the player. The fixture's
            // synthetic episode URL must never be fetched.
            Find(page.Episodes, "播放 · 第42集").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var embedded = shelf.Player ?? throw new InvalidOperationException("Missing embedded player");
            check(Window.GetWindow(embedded) == window && window.OwnedWindows.Count == 0 &&
                !shelf.PageContent.IsEnabled && embedded.MovieTitle.Text.Contains("第42集") &&
                embedded.Origin.Text.Contains("第二来源") && !shelf.CanCast(entry),
                "Episodes use the originating window and hide the inactive catalogue");
            Click(embedded.EndButton);
            check(shelf.Player == null && page.Detail.IsVisible && page.Lines.SelectedIndex == 1 &&
                page.Pages.SelectedIndex == 1 && detailReads == 2 && shelf.CanCast(entry),
                "Stop restores the same detail, line and episode page without reloading");
            Click(DeviceHomeTests.Descendants<Button>(page.DetailFeature).First(b => b.Content is string s && s.Contains("收藏")));
            Click(page.CloseDetail);
            check(!shelf.CanCast(entry) && page.Results.IsVisible && page.Results.Items.Count == 11, "return invalidates old episodes and restores search results");
            Click(page.MineTab);
            check(page.Favorites.Items.Count == 1, "favorite appears in My Library");
            var store = new CinemaCollection(directory, sources);
            var title = store.Titles(false).Single();
            var variant = title.Variants[1];
            store.Update(title, variant, entry, 52, 1800);
            store = new CinemaCollection(directory, sources);
            check(store.Position(title)?.Resume(variant, entry) == 52 &&
                store.Position(title)?.Resume(title.Variants[0], entry) == 0 &&
                !Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(directory, "cinema.bin"))).Contains("secret"),
                "favorite and progress round-trip, resume is restricted to the same variant and episode");
            store.Update(title, variant, entry, 1800, 1800);
            check(store.Position(title) == null && store.Favorite(title), "completion removes the position but retains favorites");
            store.Toggle(sources[0]);
            check(store.Titles(false).Single().Variants.Count == 1, "disabled sources are excluded on re-opening a saved title");
            check(!new CinemaCollection(directory, Array.Empty<OnlineSubscription>()).Titles(false).Any(), "removed subscriptions cannot be reopened via history");
        }
        finally
        {
            window.Close();
            Directory.Delete(directory, true);
        }
    }
}
