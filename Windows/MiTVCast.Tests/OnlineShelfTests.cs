using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace MiTVCast.Tests;

internal static class OnlineShelfTests
{
    internal static async Task RunAsync(string folder, Action<bool, string> check)
    {
        var directory = Directory.CreateDirectory(Path.Combine(folder, "online-" + Guid.NewGuid().ToString("N"))).FullName;
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        string url = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/";
        var window = new MainWindow(_ => Task.FromResult(Array.Empty<Renderer>()),
            Path.Combine(directory, "share.json"), "书房电脑")
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
            ShowInTaskbar = false, ShowActivated = false
        };
        var shelf = window.Channels;
        var guideCalls = new List<Uri>();
        var opened = new List<Uri>();
        shelf.OpenOfficial = opened.Add;
        shelf.FetchGuide = (uri, _) =>
        {
            guideCalls.Add(uri);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string json = uri == LiveGuide.ProgramsUrl
                ? $"[{{\"c\":\"cctv5\",\"t\":\"NBA 季后赛\",\"vip_flag\":0,\"ints\":{now - 60},\"inte\":{now + 3600}}}]"
                : "{\"data\":{\"cctv5plus\":{\"list\":[{\"title\":\"美职篮常规赛\",\"startTime\":" + (now + 7200) +
                  ",\"endTime\":" + (now + 9000) + "}]}}}";
            return Task.FromResult(Encoding.UTF8.GetBytes(json));
        };
        var probes = new ConcurrentBag<string>();
        var tide = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> tideResult = tide.Task;
        shelf.IsUnavailable = (uri, _) =>
        {
            probes.Add(uri.AbsolutePath);
            return uri.AbsolutePath == "/tide.m3u8" ? tideResult : Task.FromResult(uri.AbsolutePath == "/one.mp4");
        };
        bool Probed(params string[] paths) => probes.Count == paths.Length && new HashSet<string>(probes).SetEquals(paths);
        void Layout() => window.Dispatcher.Invoke(window.UpdateLayout, DispatcherPriority.Background);
        void Click(Button b) { b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Layout(); }
        void Open(string key) => Click(DeviceHomeTests.Descendants<Button>(window.DeviceList)
            .Single(b => b.DataContext is HomeDevice d && d.Key == key));
        void Capture(string name) => DeviceHomeTests.Capture((FrameworkElement)VisualTreeHelper.GetChild(window, 0),
            Path.Combine(folder, "online-" + name + ".jpg"));
        async Task WaitFor(Func<bool> ready)
        {
            for (int i = 0; i < 200 && !ready(); i++) await Task.Delay(20);
            if (!ready()) throw new TimeoutException("Online shelf did not reach the expected state");
            Layout();
        }
        async Task Reply(string body, string status = "200 OK")
        {
            var next = server.AcceptTcpClientAsync();
            if (await Task.WhenAny(next, Task.Delay(5000)) != next) throw new Exception("Missing online request");
            using var client = await next;
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
            while (await reader.ReadLineAsync() is { Length: > 0 }) { }
            var data = Encoding.UTF8.GetBytes($"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}");
            await stream.WriteAsync(data, 0, data.Length);
            await WaitFor(() => shelf.Reload.IsEnabled);
        }
        const string list = "#EXTM3U\n#EXTINF:-1 group-title=\"自然\",自然地理\npeak.m3u8\n" +
            "#EXTINF:-1 group-title=\"人文\",城市视界\ncity.m3u8\n#EXTINF:-1 group-title=\"自然\",海洋世界\nsurf.m3u8\n" +
            "#EXTINF:-1 group-title=\"生活\",慢生活\nslow.m3u8\n";
        try
        {
            window.Show();
            Layout();
            Open("live");
            await WaitFor(() => shelf.GuideReload.IsEnabled);
            check(shelf.IsVisible && shelf.NewSource.IsVisible && shelf.GuidePage.IsVisible && !window.HomePage.IsVisible &&
                shelf.Programs.Items.Count == 1 && shelf.Games.Items.Count == 1 && shelf.Previews.Items.Count == 1 &&
                guideCalls.Count == 3 && guideCalls.All(uri => uri.Host == "api.cntv.cn") && !server.Pending() && opened.Count == 0,
                "the live guide opens without subscriptions and loads only programme metadata");
            check(!DeviceHomeTests.Descendants<Button>(shelf.Previews).Any() &&
                !DeviceHomeTests.Descendants<Button>(shelf.GuidePage).Any(b => b.Name == "CastEntry"),
                "previews are read-only and official pages do not offer casting");
            Click(DeviceHomeTests.Descendants<Button>(shelf.Games).Single());
            Click(DeviceHomeTests.Descendants<Button>(shelf.Programs).Single());
            check(opened.Count == 2 && opened.All(uri => uri.AbsoluteUri == "https://tv.cctv.com/live/cctv5/") &&
                shelf.Player == null && shelf.Entries.Items.Count == 0 && probes.IsEmpty && !window.DialogShade.IsVisible,
                "the NBA game and channel launch the official page without probing or handing it to the player");
            Capture("guide");
            var fetch = shelf.FetchGuide;
            shelf.FetchGuide = (_, _) => Task.FromException<byte[]>(new IOException());
            Click(shelf.GuideReload);
            await WaitFor(() => shelf.GuideReload.IsEnabled);
            check(shelf.Programs.Items.Count == 0 && shelf.Games.Items.Count == 0 && shelf.ProgramsInfo.IsVisible,
                "a failed refresh removes obsolete links and offers a retry");
            shelf.FetchGuide = fetch;
            Click(shelf.NewSource);
            shelf.Address.Text = "file:///C:/private";
            Click(shelf.Save);
            check(shelf.Error.Text.Length > 0 && !File.Exists(Path.Combine(directory, "online-live.bin")),
                "reject file subscription before saving");
            shelf.LabelBox.Text = "山野频道";
            shelf.Address.Text = url + "channels.m3u?key=private";
            Layout();
            Capture("edit");
            Click(shelf.Save);
            await Reply(list);
            check(shelf.Entries.Items.Count == 4 && shelf.Groups.Items.Count == 4 &&
                !Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(directory, "online-live.bin"))).Contains("private"),
                "grouped channels and protected per-account subscription");
            Capture("live");
            shelf.Groups.SelectedIndex = 1;
            check(shelf.Entries.Items.Count == 2, "group filter");
            var lateGuide = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken guideToken = default;
            shelf.FetchGuide = (_, ct) => { guideToken = ct; return lateGuide.Task; };
            Click(shelf.GuideToggle);
            check(shelf.GuidePage.IsVisible && !shelf.Browser.IsVisible && !shelf.CanCast((OnlineEntry)shelf.Entries.Items[0]),
                "official programmes are available alongside existing subscriptions");
            Click(shelf.ReturnButton);
            lateGuide.SetResult(Encoding.UTF8.GetBytes("[]"));
            shelf.FetchGuide = fetch;
            check(guideToken.IsCancellationRequested && shelf.Browser.IsVisible && !shelf.GuidePage.IsVisible &&
                shelf.Groups.SelectedIndex == 1 && shelf.Entries.Items.Count == 2 && !server.Pending(),
                "returning cancels programme requests and restores the filtered subscription without reloading");
            Layout();
            var channels = shelf.Entries.Items.Cast<OnlineEntry>().ToArray();
            // Exercise the real card without yielding to Loaded or opening the stream.
            DeviceHomeTests.Descendants<Button>(shelf.Entries)
                .Single(b => b.Name == "OpenEntry" && b.DataContext == channels[0])
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var player = shelf.Player ?? throw new InvalidOperationException("Missing live player");
            check(Window.GetWindow(player) == window && player.Timeline.Visibility == Visibility.Collapsed &&
                player.Tuning.Visibility == Visibility.Visible, "Live playback replaces the grid and offers channels without a timeline");
            player.Previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(player.CurrentChannel == channels[1] && player.MovieTitle.Text == "海洋世界", "previous channel wraps in the filtered group");
            player.Next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(player.CurrentChannel == channels[0], "next channel returns to the first filtered entry");
            Click(player.ReturnButton);
            check(shelf.Player == null && shelf.Entries.SelectedItem == channels[0] && shelf.Groups.SelectedIndex == 1,
                "Back restores the live group and tuned row");
            shelf.Search.Text = "海";
            check(shelf.Entries.Items.Count == 1 && shelf.Entries.SelectedItem is OnlineEntry { Title: "海洋世界" },
                "channel search within selected group");
            check(probes.IsEmpty && !shelf.Checking, "saving, browsing and searching never probe streams");

            string refreshed = list.Replace("surf.m3u8", "tide.m3u8");
            Click(shelf.Reload);
            check(probes.IsEmpty && !shelf.Reload.IsEnabled, "refresh fetches the list before checking streams");
            await Reply(refreshed);
            await WaitFor(() => probes.Contains("/tide.m3u8"));
            check(shelf.Checking && shelf.Search.IsEnabled && shelf.Entries.IsEnabled &&
                shelf.Entries.SelectedItem is OnlineEntry current && current.Url.AbsolutePath == "/tide.m3u8",
                "the refreshed list is usable while a stream check is pending");
            shelf.Search.Clear();
            check(shelf.Entries.Items.Count == 2, "the selected group remains browsable during checks");
            shelf.Search.Text = "洋";
            tide.SetResult(true);
            await WaitFor(() => !shelf.Checking);
            string[] freshPaths = { "/peak.m3u8", "/city.m3u8", "/tide.m3u8", "/slow.m3u8" };
            check(Probed(freshPaths) && shelf.Entries.Items.Count == 0 &&
                shelf.Groups.SelectedItem is "自然" && shelf.Search.Text == "洋" &&
                shelf.HealthStatus.IsVisible && shelf.HealthStatus.Text.Contains("已隐藏 1 项") && shelf.ShowHidden.IsVisible,
                "refresh checks the new page and hides unavailable channels without resetting the active filters");
            shelf.ShowHidden.IsChecked = true;
            check(shelf.Entries.Items.Count == 1 && shelf.Entries.SelectedItem is OnlineEntry { Title: "海洋世界" },
                "hidden results remain accessible even when the filtered list is empty");
            shelf.ShowHidden.IsChecked = false;
            shelf.Search.Clear();
            shelf.Groups.SelectedIndex = 0;
            check(shelf.Entries.Items.Count == 3, "other channels remain available after checking");
            probes = new ConcurrentBag<string>();
            tideResult = Task.FromResult(false);
            shelf.Refresh(); // Ctrl+R
            await Reply(refreshed);
            await WaitFor(() => !shelf.Checking);
            check(Probed(freshPaths) && shelf.Entries.Items.Count == 4 && !shelf.ShowHidden.IsVisible,
                "a new refresh rechecks and restores recovered streams");

            probes = new ConcurrentBag<string>();
            shelf.Groups.SelectedIndex = 1;
            shelf.Search.Text = "海";
            Click(shelf.Reload);
            await Reply("", "503 Unavailable");
            check(shelf.Retry.IsVisible && !shelf.Status.Text.Contains("private") && shelf.Entries.Items.Count == 0,
                "failed refresh hides stale playback addresses and query credentials");
            check(probes.IsEmpty && !shelf.Checking, "a failed reload never checks the stale list");
            Click(shelf.Retry);
            await Reply(list);
            await WaitFor(() => !shelf.Checking);
            check(Probed("/peak.m3u8", "/city.m3u8", "/surf.m3u8", "/slow.m3u8") &&
                shelf.Groups.SelectedItem is "自然" && shelf.Search.Text == "海" &&
                shelf.Entries.Items.Count == 1, "successful retry restores filters and checks the new list");
            probes = new ConcurrentBag<string>();
            Click(shelf.Edit);
            shelf.Address.Text = url + "updated.m3u";
            Click(shelf.Save);
            await Reply(list);
            check(new OnlineSubscriptions(directory, true).Read().Single().Url.AbsolutePath == "/updated.m3u",
                "editing a live address replaces it atomically");
            Click(shelf.ReturnButton);
            Open("vod");
            check(shelf.Start.IsVisible && shelf.Heading.Text == "在线影视" && shelf.Sources.Items.Count == 0 &&
                !shelf.GuidePage.IsVisible && !shelf.GuideToggle.IsVisible && guideCalls.Count == 3,
                "live and on-demand subscriptions are independent");
            Click(shelf.Start);
            shelf.LabelBox.Text = "暮色剧场";
            shelf.Address.Text = url + "sites.json";
            Click(shelf.Save);
            const string catalog = "{\"sites\":[{\"name\":\"光影纪行\",\"type\":1,\"api\":\"/api\"}]}";
            await Reply(catalog);
            Click(shelf.Reload);
            await Reply(catalog);
            await WaitFor(() => !shelf.Checking);
            check(probes.IsEmpty && !server.Pending(), "refreshing a catalog never probes or follows site folders");
            check(!DeviceHomeTests.Descendants<Button>(shelf.Entries).Any(b => b.Name == "CastEntry" && b.IsVisible),
                "a site cannot be cast as a stream");
            Click(DeviceHomeTests.Descendants<Button>(shelf.Entries).First(b => b.DataContext is OnlineEntry { IsFolder: true }));
            await Reply("{\"list\":[{\"vod_name\":\"海岸来信\",\"vod_play_url\":\"第一集$one.mp4#第二集$two.m3u8\"}]}");
            check(shelf.Entries.Items.Count == 2 && shelf.Entries.SelectedItem is OnlineEntry { IsFolder: false },
                "Type 1 source navigates to direct playable episodes");
            Capture("vod");
            var episodeCast = DeviceHomeTests.Descendants<Button>(shelf.Entries)
                .Single(b => b.Name == "CastEntry" && b.DataContext is OnlineEntry i && i.Title.Contains("第二集"));
            Click(episodeCast);
            check(episodeCast.IsVisible && window.DialogShade.IsVisible && window.DialogTitle.Text.Contains("未找到") &&
                shelf.Entries.SelectedIndex == 1 && !server.Pending(), "second episode targets its own row; no implicit local playback");
            Click(window.Dismiss);
            check(probes.IsEmpty && !shelf.Checking, "opening a site does not check its episodes");
            Click(shelf.Reload);
            await Reply("{\"page\":1,\"pagecount\":2,\"list\":[{\"vod_name\":\"海岸来信\",\"vod_play_url\":\"one.mp4#two.m3u8\"}," +
                "{\"vod_name\":\"城市\",\"vod_id\":42}]}");
            await WaitFor(() => !shelf.Checking);
            var visible = shelf.Entries.Items.Cast<OnlineEntry>().ToArray();
            check(Probed("/one.mp4", "/two.m3u8") && visible.Length == 2 && visible.Count(i => i.IsFolder) == 1 &&
                shelf.Pager.IsVisible && shelf.NextPage.IsEnabled && !shelf.PreviousPage.IsEnabled &&
                visible.Any(i => !i.IsFolder && i.Url.AbsolutePath == "/two.m3u8") &&
                !server.Pending(), "VOD refresh checks only direct episodes, preserving details and a separate pager");
            shelf.ShowHidden.IsChecked = true;
            check(shelf.Entries.Items.Count == 1 && shelf.Entries.SelectedItem is OnlineEntry hidden &&
                hidden.Url.AbsolutePath == "/one.mp4", "the hidden view lists only the unavailable VOD episode");
            shelf.ShowHidden.IsChecked = false;
            probes = new ConcurrentBag<string>();
            shelf.Search.Text = "山城";
            check(shelf.SiteSearch.IsVisible && shelf.Entries.Items.Count == 2 && !server.Pending(),
                "typing a remote search keeps this page until the user submits");
            Click(shelf.SiteSearch);
            await Reply("{\"page\":1,\"pagecount\":2,\"list\":[{\"vod_name\":\"山城夜色\",\"vod_id\":23}]}");
            check(shelf.Entries.SelectedItem is OnlineEntry { Title: "山城夜色" } && shelf.Search.Text == "山城" &&
                shelf.ClearSearch.IsVisible && shelf.NextPage.IsEnabled, "site search keeps the search term in the field");
            Click(shelf.NextPage);
            await Reply("{\"page\":2,\"pagecount\":2,\"list\":[{\"vod_name\":\"山城之春\",\"vod_id\":24}]}");
            check(shelf.PreviousPage.IsEnabled && !shelf.NextPage.IsEnabled && shelf.Search.Text == "山城" &&
                shelf.PageLabel.Text == "2 / 2", "site search preserves the term and pager on the final page");
            Click(DeviceHomeTests.Descendants<Button>(shelf.Entries).Single(b =>
                b.Name == "OpenEntry" && b.DataContext is OnlineEntry { IsFolder: true }));
            await Reply("{\"list\":[{\"vod_id\":24,\"vod_play_url\":\"第一集$a.mp4#第二集$b.m3u8\"}]}");
            check(shelf.Entries.SelectedItem is OnlineEntry { Title: "第一集", PlaybackTitle: "山城之春 · 第一集" } &&
                !shelf.SiteSearch.IsVisible, "compact episode cards retain series names in the player and TV handoff");
            Click(shelf.ReturnButton);
            await Reply("{\"page\":2,\"pagecount\":2,\"list\":[{\"vod_name\":\"山城之春\",\"vod_id\":24}]}");
            check(shelf.Search.Text == "山城" && shelf.PageLabel.Text == "2 / 2", "back restores the selected search page");
            Click(shelf.ClearSearch);
            await Reply("{\"list\":[{\"vod_name\":\"海岸来信\",\"vod_play_url\":\"one.mp4\"}]}");
            check(shelf.Search.Text == "" && !shelf.Pager.IsVisible, "clearing search restores the original site");
            Click(shelf.ReturnButton);
            await Reply(catalog);
            check(shelf.Entries.Items.Count == 1 && shelf.Title.Text == "暮色剧场", "back returns to the parent catalog");
            Click(shelf.Edit);
            Click(shelf.Remove);
            check(new OnlineSubscriptions(directory, false).Read().Count == 1, "removal requires confirmation");
            Click(shelf.Remove);
            check(shelf.Start.IsVisible && new OnlineSubscriptions(directory, false).Read().Count == 0,
                "removing the last subscription restores the empty screen");
            Click(shelf.Start);
            shelf.LabelBox.Text = "短片";
            shelf.Address.Text = url + "direct.m3u8";
            Click(shelf.Save);
            await Reply("#EXTM3U\n#EXT-X-TARGETDURATION:8\n#EXTINF:8,\nclip.ts\n#EXT-X-ENDLIST\n");
            shelf.IsUnavailable = (link, _) => Task.FromResult(link.AbsolutePath == "/direct.m3u8");
            Click(shelf.Reload);
            await WaitFor(() => !shelf.Checking);
            check(shelf.ShowHidden.IsVisible && shelf.Entries.Items.Count == 0 && !shelf.Retry.IsVisible,
                "a missing direct HLS subscription is hidden without losing the subscription or the review action");
            Click(shelf.Edit);
            Click(shelf.Remove);
            Click(shelf.Remove);
            Click(shelf.ReturnButton);
            Open("live");
            await Reply(list);
            check(shelf.Entries.Items.Count == 4, "reopening reloads the stored live subscription");
            check(probes.IsEmpty && !shelf.Checking && !shelf.ShowHidden.IsVisible,
                "site search, back and reopening a subscription do not probe streams or carry hidden results");

            var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var late = new TaskCompletionSource<bool>();
            shelf.IsUnavailable = (_, token) => { started.TrySetResult(token); return late.Task; };
            Click(shelf.Reload);
            await Reply(list);
            await WaitFor(() => started.Task.IsCompleted);
            var checking = await started.Task;
            Click(shelf.ReturnButton);
            check(checking.IsCancellationRequested && !shelf.Checking, "leaving cancels outstanding stream checks");
            Open("live");
            await Reply(list);
            await Task.Run(() => late.SetResult(true));
            Layout();
            check(!shelf.Checking && !shelf.ShowHidden.IsVisible && shelf.Entries.Items.Count == 4,
                "a late result cannot hide entries after reopening the same subscription");
            Click(shelf.Reload);
            Click(shelf.ReturnButton);
            Open("vod");
            check(shelf.Start.IsVisible && !shelf.Browser.IsVisible, "leaving during a fetch invalidates the previous page");

            string local = Path.Combine(directory, "测试片单.m3u");
            File.WriteAllText(local, "#EXTM3U\n#EXTINF:-1 group-title=\"自然\",海洋\nhttps://example.invalid/a.mp4\n" +
                "#EXTINF:-1,山谷\nhttps://example.invalid/b.mp4\n#EXTINF:-1,山谷副本\nhttps://example.invalid/b.mp4\n");
            probes = new ConcurrentBag<string>();
            shelf.IsUnavailable = (link, _) => { probes.Add(link.AbsolutePath); return Task.FromResult(link.AbsolutePath == "/b.mp4"); };
            Click(shelf.Start);
            shelf.ImportFile(local);
            Layout();
            check(!shelf.Address.IsVisible && shelf.LabelBox.Text == "测试片单" && shelf.SourceKind.Text.Contains("3"),
                "import previews the count and suggests a local name");
            File.Delete(local);
            Click(shelf.Save);
            await WaitFor(() => shelf.Reload.IsEnabled && shelf.Entries.Items.Count == 3);
            check(probes.IsEmpty && shelf.Title.Text == "测试片单", "open a saved copy without reading the old path or probing links");
            Click(shelf.Reload);
            await WaitFor(() => shelf.Reload.IsEnabled && !shelf.Checking);
            check(Probed("/a.mp4", "/b.mp4") && shelf.HealthStatus.Text.Contains("已隐藏 2 项") &&
                shelf.Entries.Items.Count == 1 && shelf.Entries.SelectedItem is OnlineEntry { Title: "海洋" },
                "one check per distinct link suppresses both copies of the missing film");
            Capture("checked");
            shelf.ShowHidden.IsChecked = true;
            check(shelf.Entries.Items.Count == 2, "the unavailable list keeps both titles");
            Click(shelf.Edit);
            shelf.LabelBox.Text = "新片单";
            Click(shelf.Save);
            await WaitFor(() => shelf.Reload.IsEnabled && shelf.Entries.Items.Count == 3);
            check(shelf.Title.Text == "新片单" && new OnlineSubscriptions(directory, false).Read().Single().Playlist != null,
                "editing the name retains the original imported list and never writes the hidden filter");
            Click(shelf.ReturnButton);
            string large = string.Concat(Enumerable.Range(1, 10000).Select(i =>
                $"#EXTINF:-1 group-title=\"自然\",山野纪行 {i}\nhttps://example.invalid/{i}.mp4\n"));
            new OnlineSubscriptions(directory, false).Save(new[] {
                OnlineSubscription.Import("纪录片精选", large, false),
                new OnlineSubscription("云端剧场", new Uri("https://example.invalid/api.php/provide/vod/"))
            });
            shelf.Cinema.Fetch = (_, _) => Task.FromResult(Encoding.UTF8.GetBytes("{}"));
            Open("vod");
            check(shelf.Cinema.IsVisible, "a compatible subscription opens the film home alongside imported lists");
            Click(shelf.Cinema.SettingsButton);
            Click(shelf.Cinema.ManageButton);
            await WaitFor(() => shelf.Reload.IsEnabled && shelf.Entries.Items.Count == 10000);
            var grid = DeviceHomeTests.Descendants<OnlineGrid>(shelf.Entries).Single();
            check(grid.Children.Count > 0 && grid.Children.Count < 100,
                "large catalogs only realize visible cards");
            shelf.Entries.ScrollIntoView(shelf.Entries.Items[9999]);
            await WaitFor(() => shelf.Entries.ItemContainerGenerator.ContainerFromIndex(9999) != null);
            window.Width = window.MinWidth;
            Layout();
            check(grid.Children.Count < 100 && grid.VerticalOffset > 0, "compact grid preserves scroll position on resize");
            shelf.Search.Text = "纪行 10000";
            Layout();
            check(shelf.Entries.Items.Count == 1 && grid.VerticalOffset == 0, "filtering resets the virtual grid at the last row");
        }
        finally
        {
            server.Stop();
            window.Close();
            Directory.Delete(directory, true);
        }
    }
}
