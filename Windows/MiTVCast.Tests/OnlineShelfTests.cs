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
        void Layout() => window.Dispatcher.Invoke(window.UpdateLayout, DispatcherPriority.Background);
        void Click(Button b) { b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Layout(); }
        void Open(string key) => Click(DeviceHomeTests.Descendants<Button>(window.DeviceList)
            .Single(b => b.DataContext is HomeDevice d && d.Key == key));
        void Capture(string name) => DeviceHomeTests.Capture((FrameworkElement)VisualTreeHelper.GetChild(window, 0),
            Path.Combine(folder, "online-" + name + ".jpg"));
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
            for (int i = 0; i < 200 && !shelf.Reload.IsEnabled; i++) await Task.Delay(20);
            Layout();
        }
        const string list = "#EXTM3U\n#EXTINF:-1 group-title=\"自然\",自然地理\npeak.m3u8\n" +
            "#EXTINF:-1 group-title=\"人文\",城市视界\ncity.m3u8\n#EXTINF:-1 group-title=\"自然\",海洋世界\nsurf.m3u8\n" +
            "#EXTINF:-1 group-title=\"生活\",慢生活\nslow.m3u8\n";
        try
        {
            window.Show();
            Layout();
            Open("live");
            check(shelf.IsVisible && shelf.Start.IsVisible && !window.HomePage.IsVisible && !server.Pending(),
                "online TV works with no devices and no initial network request");
            Capture("empty");
            Click(shelf.Start);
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
            var channels = shelf.Entries.Items.Cast<OnlineEntry>().ToArray();
            var player = new OnlinePlayer(channels[0], channels);
            Click(player.Previous);
            check(player.CurrentChannel == channels[1] && player.Heading.Text == "海洋世界", "previous channel wraps in the filtered group");
            Click(player.Next);
            check(player.CurrentChannel == channels[0], "next channel returns to the first filtered entry");
            player.Close();
            shelf.Search.Text = "海";
            check(shelf.Entries.Items.Count == 1 && shelf.Entries.SelectedItem is OnlineEntry { Title: "海洋世界" },
                "channel search within selected group");
            Click(shelf.Reload);
            await Reply("", "503 Unavailable");
            check(shelf.Retry.IsVisible && !shelf.Status.Text.Contains("private") && shelf.Entries.Items.Count == 0,
                "failed refresh hides stale playback addresses and query credentials");
            Click(shelf.Retry);
            await Reply(list);
            check(shelf.Entries.Items.Count == 1, "successful retry restores filter");
            Click(shelf.Edit);
            shelf.Address.Text = url + "updated.m3u";
            Click(shelf.Save);
            await Reply(list);
            check(new OnlineSubscriptions(directory, true).Read().Single().Url.AbsolutePath == "/updated.m3u",
                "editing a live address replaces it atomically");
            Click(shelf.ReturnButton);
            Open("vod");
            check(shelf.Start.IsVisible && shelf.Heading.Text == "在线影视" && shelf.Sources.Items.Count == 0,
                "live and on-demand subscriptions are independent");
            Click(shelf.Start);
            shelf.LabelBox.Text = "暮色剧场";
            shelf.Address.Text = url + "sites.json";
            Click(shelf.Save);
            const string catalog = "{\"sites\":[{\"name\":\"光影纪行\",\"type\":1,\"api\":\"/api\"}]}";
            await Reply(catalog);
            Click(DeviceHomeTests.Descendants<Button>(shelf.Entries).First(b => b.DataContext is OnlineEntry { IsFolder: true }));
            await Reply("{\"list\":[{\"vod_name\":\"海岸来信\",\"vod_play_url\":\"第一集$one.mp4#第二集$two.m3u8\"}]}");
            check(shelf.Entries.Items.Count == 2 && shelf.Entries.SelectedItem is OnlineEntry { IsFolder: false },
                "Type 1 source navigates to direct playable episodes");
            Capture("vod");
            shelf.Search.Text = "山城";
            check(shelf.SiteSearch.IsVisible && shelf.Entries.Items.Count == 0, "Type 1 offers an explicit search beyond this page");
            Click(shelf.SiteSearch);
            await Reply("{\"list\":[{\"vod_name\":\"山城夜色\",\"vod_play_url\":\"night.mp4\"}]}");
            check(shelf.Entries.SelectedItem is OnlineEntry { Title: "山城夜色" }, "site search opens a new result set");
            Click(shelf.ReturnButton);
            await Reply("{\"list\":[{\"vod_name\":\"海岸来信\",\"vod_play_url\":\"one.mp4\"}]}");
            Click(shelf.ReturnButton);
            await Reply(catalog);
            check(shelf.Entries.Items.Count == 1 && shelf.Title.Text == "暮色剧场", "back returns to the parent catalog");
            Click(shelf.Edit);
            Click(shelf.Remove);
            check(new OnlineSubscriptions(directory, false).Read().Count == 1, "removal requires confirmation");
            Click(shelf.Remove);
            check(shelf.Start.IsVisible && new OnlineSubscriptions(directory, false).Read().Count == 0,
                "removing the last subscription restores the empty screen");
            Click(shelf.ReturnButton);
            Open("live");
            await Reply(list);
            check(shelf.Entries.Items.Count == 4, "reopening reloads the stored live subscription");
            Click(shelf.Reload);
            Click(shelf.ReturnButton);
            Open("vod");
            check(shelf.Start.IsVisible && !shelf.Browser.IsVisible, "leaving during a fetch invalidates the previous page");
        }
        finally
        {
            server.Stop();
            window.Close();
            Directory.Delete(directory, true);
        }
    }
}
