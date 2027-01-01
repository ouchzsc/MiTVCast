using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;

namespace MiTVCast.Tests;

internal static class SharingTests
{
    private const string DeviceName = "Mira's Studio";

    private static async Task WaitAsync(Func<bool> ready)
    {
        var timer = Stopwatch.StartNew();
        while (!ready() && timer.Elapsed.TotalSeconds < 5) await Task.Delay(25);
        if (!ready()) throw new TimeoutException("Waiting for directory/UI update");
    }

    private static async Task<bool> ClosedAsync(SocketTV.Connection connection)
    {
        try { await connection.ReadAsync(); return false; }
        catch (IOException) { return true; }
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task<string> DeviceIdAsync(SocketTV.Connection channel, string folder)
    {
        string json = await channel.ReadAsync();
        var hello = new TVMessage(json);
        if (hello.Operation != "library" || hello.Text("name") != folder || hello.Text("platform") != "Windows" ||
            !TVMessage.IsID(hello.Text("deviceId")) || hello.Text("device") != DeviceName ||
            new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json).Count != 5)
            throw new Exception("Invalid multi-device announcement");
        return hello.Text("deviceId")!;
    }

    private static async Task<string> BrowseAsync(SocketTV.Connection channel, string folder, string name, bool directory)
    {
        await channel.SendAsync(new { op = "browse", id = folder, offset = 0 });
        string json = await channel.ReadAsync();
        var reply = new TVMessage(json);
        if (reply.Operation != "page" || reply.Text("id") != folder || reply.Number("total") != 1 ||
            reply.Number("offset") != 0 || json.Contains(@"\") || json.Contains("identity"))
            throw new Exception("Invalid page or exposed path: " + json);
        var page = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
        var item = ((System.Collections.IList)page["items"]).Cast<Dictionary<string, object>>().Single();
        if (item.Count != 4 || (string)item["name"] != name || (bool)item["folder"] != directory ||
            !TVMessage.IsID((string)item["id"]) || !item.ContainsKey("size"))
            throw new Exception("Invalid library item: " + json);
        return (string)item["id"];
    }

    private static async Task TestVideoOnlyAsync(string folder, Action<bool, string> check)
    {
        using var tv = new SocketTV();
        string directory = Path.Combine(folder, "torrent-test-" + Guid.NewGuid().ToString("N"));
        string root = Path.Combine(directory, "shared");
        string settings = Path.Combine(directory, "test.json");
        bool played = false;
        using var share = new FolderShare(settings, (_, _, _) => { played = true; return Task.CompletedTask; }, deviceName: DeviceName);
        share.Update(new[] { tv.Target });
        Directory.CreateDirectory(root);
        try
        {
            const string metadata = "隐藏文件.torrent", movie = "可见影片.mp4";
            File.WriteAllBytes(Path.Combine(root, metadata), new byte[] { 1, 2, 3, 4 });
            var accept = tv.AcceptAsync();
            share.Start(root, tv.Target);
            using var legacy = await accept;
            await legacy.ReadAsync();
            await legacy.SendAsync(new { op = "browse", id = "", offset = 0 });
            var empty = await legacy.ReadAsync();
            var page = new TVMessage(empty);
            check(page.Operation == "page" && page.Number("total") == 0 &&
                ((System.Collections.IList)new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(empty)["items"]).Count == 0,
                "torrent-only share is empty for old TVs");
            share.Stop();

            File.WriteAllBytes(Path.Combine(root, movie), new byte[] { 5, 6 });
            string torrentGreeting = new JavaScriptSerializer().Serialize(new
            {
                op = "hello", version = 1, receiverID = tv.ID, library = 1, torrent = 1
            });
            foreach (bool multiple in new[] { false, true })
            {
                accept = tv.AcceptAsync(multiple ? tv.MultiGreeting : torrentGreeting);
                share.Start(root, tv.Target);
                using var channel = await accept;
                string announcement = await channel.ReadAsync();
                check(new TVMessage(announcement).Operation == "library" &&
                    !new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(announcement).ContainsKey("torrent"),
                    "clients advertising torrent support receive no such feature announcement");
                var id = await BrowseAsync(channel, "", movie, false);
                foreach (var correlation in new[] { Guid.NewGuid().ToString("D"), "bad" })
                {
                    string? expected = multiple && TVMessage.IsID(correlation) ? correlation : null;
                    int extra = expected == null ? 0 : 1;
                    async Task<TVMessage> Reply(string op, int fields)
                    {
                        string json = await channel.ReadAsync();
                        var message = new TVMessage(json);
                        check(message.Operation == op && message.Text("requestId") == expected &&
                            new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json).Count == fields + extra,
                            "correlate only supported requests with valid IDs for " + op);
                        return message;
                    }
                    await channel.SendAsync(new { op = "browse", id = "", offset = 0, requestId = correlation });
                    await Reply("page", 5);
                    // A legacy client can still send the retired operation. Even a valid, currently
                    // visible movie ID must never start playback or yield any bytes in response.
                    foreach (var (op, invalid) in new[] { ("browse", "../bad"), ("select", metadata),
                        ("torrent", metadata), ("torrent", Guid.NewGuid().ToString("D")), ("torrent", id) })
                    {
                        await channel.SendAsync(new { op, id = invalid, offset = 0, requestId = correlation });
                        var error = await Reply("libraryError", 2);
                        check(!played && error.Text("error") is string reason && reason.Length > 0 &&
                            !reason.Contains(invalid) && !reason.Contains(directory) && !reason.Contains(metadata),
                            "invalid " + op + " request exposes neither file data nor paths and cannot start a cast");
                    }
                    check(await BrowseAsync(channel, "", movie, false) == id,
                        "denied legacy requests leave only the original playable video visible");
                }
                share.Stop();
            }
        }
        finally
        {
            share.Stop();
            Directory.Delete(directory, true);
        }
    }

    public static async Task RunAsync(string folder, string movie, Renderer dlna, bool audio, Action<bool, string> check)
    {
        string prefix = new string('a', 95);
        check(TVMessage.Clean(prefix + "📺", "", 96) == prefix &&
            !TVMessage.Clean("PC\t01", "", 96).Any(char.IsControl), "device names fit 96 UTF-16 units without splitting characters");
        await TestVideoOnlyAsync(folder, check);
        using var tv = new SocketTV();
        var both = Renderer.Ordered(new[] { dlna, tv.Target });
        check(Renderer.Preferred(both, null) == tv.Target && Renderer.Preferred(both, dlna) == tv.Target &&
            Renderer.Preferred(both, dlna, true) == dlna && Renderer.Preferred(new[] { dlna }, tv.Target) == dlna &&
            Renderer.Preferred(new[] { dlna }, tv.Target, true) == null, "receiver priority, explicit pin and DLNA fallback");

        string directory = Path.Combine(folder, "share-test-" + Guid.NewGuid().ToString("N"));
        string root = Path.Combine(directory, "电视共享");
        string series = Path.Combine(root, "剧集");
        const string episode = "选片 第1集";
        string file = Path.Combine(series, episode + ".mp4");
        string settings = Path.Combine(directory, "share.json");
        string deviceFile = Path.Combine(directory, "device.id");
        Directory.CreateDirectory(series);
        File.Copy(movie, file);
        var discovered = both;
        MainWindow Window() => new(_ => Task.FromResult(discovered), settings, deviceName: DeviceName)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
            ShowInTaskbar = false, ShowActivated = false
        };
        var window = Window();
        try
        {
            window.Show();
            await WaitAsync(() => window.Services.Items.Count == 2);
            check(window.Sharing.Root == null && !File.Exists(settings) && window.Services.SelectedItem == tv.Target,
                "no sharing until explicit selection, primary TV receiver");
            var accept = tv.AcceptAsync();
            window.Sharing.Start(root, tv.Target);
            using var channel = await accept;
            string legacy = await channel.ReadAsync();
            var hello = new TVMessage(legacy);
            check(hello.Operation == "library" && hello.Text("name") == "电视共享" && File.Exists(settings) &&
                !File.Exists(deviceFile) && new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(legacy).Count == 2,
                "library announces only folder name after checking receiver");
            await channel.SendAsync(new { op = "state", state = "STOPPED" });
            foreach (var request in new object[] {
                new { op = "browse", id = "..", offset = 0 }, new { op = "browse", id = "", offset = -1 },
                new { op = "select", id = file }, new { op = "select", id = Guid.NewGuid().ToString() } })
            {
                await channel.SendAsync(request);
                string error = await channel.ReadAsync();
                check(new TVMessage(error).Operation == "libraryError" && !error.Contains("选片") && !error.Contains(directory),
                    "reject invalid directory request without leaking a path");
            }
            string sub = await BrowseAsync(channel, "", "剧集", true);
            string item = await BrowseAsync(channel, sub, episode + ".mp4", false);
            check(window.Sharing.Online && window.ShareName.Text == "电视共享", "remote browses root and enters a subfolder");
            discovered = new[] { dlna };
            Click(window.RefreshButton);
            check((window.Services.SelectedItem as Renderer)?.IsReceiver == true,
                "a missed mDNS response does not displace a connected library");
            discovered = both;
            Click(window.RefreshButton);

            // A second connection carries playback, leaving the directory socket usable.
            await channel.SendAsync(new { op = "select", id = item, requestId = Guid.NewGuid().ToString("D") });
            using var player = await tv.AcceptAsync(tv.MultiGreeting);
            string mediaId;
            using (var source = VideoServer.Open(file)) mediaId = LibraryEntry.MediaId(source);
            if (audio)
            {
                var query = new TVMessage(await player.ReadAsync());
                check(query.Operation == "resume" && query.Text("mediaId") == mediaId,
                    "shared live video requests the direct file's resume position");
                await player.SendAsync(new { op = "resume", mediaId, seconds = 0 });
            }
            var load = new TVMessage(await player.ReadAsync());
            var url = load.Text("url")!;
            check(load.Operation == "load" && load.Text("title") == episode && load.Text("mediaId") == mediaId && load.Text("requestId") == null &&
                url.EndsWith(audio ? ".ts" : ".mp4"), "shared and direct playback use the same media ID");
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            var data = new byte[188];
            using var stream = await response.Content.ReadAsStreamAsync();
            check(await stream.ReadAsync(data, 0, data.Length) > 0 && (!audio || data[0] == 0x47),
                "pinned selection reaches the TV over HTTP");
            await player.SendAsync(new { op = "state", state = "PLAYING", elapsed = 1, duration = 24, url });
            await WaitAsync(() => window.PauseButton.IsEnabled);
            Click(window.CastBack);
            check(window.HomeSharing.IsVisible && window.ResumeCast.IsVisible && window.Sharing.Online,
                "Active sharing remains visible and connected alongside playback on the home screen");
            Click(window.ResumeCast);
            await channel.SendAsync(new { op = "select", id = item });
            var busy = new TVMessage(await channel.ReadAsync());
            check(busy.Operation == "libraryError" && busy.Text("error")!.Contains("正在投屏"), "busy playback cannot be replaced by a selection");
            await player.SendAsync(new { op = "state", state = "STOPPED", elapsed = 0, duration = 0, url = "" });
            await WaitAsync(() => window.CastButton.IsEnabled);
            check(await BrowseAsync(channel, sub, episode + ".mp4", false) == item, "TV back returns to the same directory");
            channel.Dispose();
            using var reconnected = await tv.AcceptAsync(tv.MultiGreeting);
            var deviceId = await DeviceIdAsync(reconnected, "电视共享");
            check(deviceId != tv.ID && File.ReadAllText(deviceFile) == deviceId,
                "multi-library reconnect announces the exact device name and a separate, persistent computer ID");

            window.Close();
            window = Window();
            var restored = tv.AcceptAsync(tv.SeekGreeting(1));
            window.Show();
            using var second = await restored;
            check(await DeviceIdAsync(second, "电视共享") == deviceId, "verified share restores computer identity across app restarts");
            var newSub = await BrowseAsync(second, "", "剧集", true);
            var nextItem = await BrowseAsync(second, newSub, episode + ".mp4", false);
            foreach (var invalid in new object[] { new { op = "select", id = nextItem },
                new { op = "select", id = nextItem, requestId = "invalid" } })
            {
                await second.SendAsync(invalid);
                check(new TVMessage(await second.ReadAsync()).Operation == "libraryError", "reject missing or invalid selection UUID");
            }
            string requestId = Guid.NewGuid().ToString("D");
            await second.SendAsync(new { op = "select", id = nextItem, requestId });
            using var secondPlayer = await tv.AcceptAsync(tv.SeekGreeting(1));
            if (audio)
            {
                var query = new TVMessage(await secondPlayer.ReadAsync());
                check(query.Operation == "resume" && query.Text("requestId") == null, "resume query omits selection UUID");
                await secondPlayer.SendAsync(new { op = "resume", mediaId, seconds = 0 });
            }
            var selected = new TVMessage(await secondPlayer.ReadAsync());
            check(selected.Operation == "load" && selected.Text("requestId") == requestId && selected.Text("mediaId") == mediaId,
                "selection UUID crosses from library to initial player load");
            await WaitAsync(() => window.EndSharing.IsEnabled);
            check(selected.Number("liveSeek") == (audio ? 1 : (int?)null), "only live selections offer TV-controlled seeking");
            if (audio)
            {
                var seek = new { op = "liveSeek", url = selected.Text("url"), seconds = 13 };
                await second.SendAsync(seek);
                check(new TVMessage(await second.ReadAsync()).Operation == "libraryError",
                    "the catalog socket cannot restart the player even with its exact URL");
                await secondPlayer.SynchronizeAsync();
                await secondPlayer.SendAsync(seek);
                var rotated = new TVMessage(await secondPlayer.ReadAsync());
                check(rotated.Operation == "load" && rotated.Number("liveSeek") == 1 && rotated.Number("offset") == 13 &&
                    rotated.Number("duration") == selected.Number("duration") - 13 && rotated.Text("url") != seek.url &&
                    rotated.Text("url")?.EndsWith("/video.ts") == true && rotated.Text("mediaId") == mediaId &&
                    rotated.Text("requestId") == null, "the live player restarts without repeating a library selection");
                await WaitAsync(() => window.EndSharing.IsEnabled);
            }
            Click(window.EndSharing);
            check(new TVMessage(await secondPlayer.ReadAsync()).Operation == "stop", "stopping sharing stops directory playback");
            await WaitAsync(() => window.Sharing.Root == null && window.FileTitle.Text == "局域网直传");
            check(!File.Exists(settings) && await ClosedAsync(second), "stop closes library socket and forgets destination");

            var changed = tv.AcceptAsync(tv.MultiGreeting);
            window.Sharing.Start(series, tv.Target);
            using var different = await changed;
            check(await DeviceIdAsync(different, "剧集") == deviceId, "change of shared folder preserves computer ID");
            await BrowseAsync(different, "", episode + ".mp4", false);
            window.Sharing.Stop();

            var mismatch = tv.AcceptAsync(new JavaScriptSerializer().Serialize(new
            {
                op = "hello", version = 1, library = 1, receiverID = Guid.NewGuid().ToString("D")
            }));
            window.Sharing.Start(root, tv.Target);
            using var stranger = await mismatch;
            check(await ClosedAsync(stranger) && !File.Exists(settings), "wrong TV receives neither the folder name nor any pages");
            window.Sharing.Stop();
        }
        finally
        {
            if (window.IsLoaded) window.Close();
            File.Delete(file);
            File.Delete(settings);
            File.Delete(deviceFile);
            Directory.Delete(series);
            Directory.Delete(root);
            Directory.Delete(directory);
        }
    }
}
