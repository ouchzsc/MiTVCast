using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MiTVCast.Tests;

internal static class OnlineFeedTests
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        check(OnlineFeed.ValidUrl("https://media.invalid:8443/a/片单.m3u") != null &&
            new[] { "file:///C:/demo.mp4", "ftp://example.invalid", "http://name:pass@host/a", "javascript:void(0)",
                "https://host/a\r\nheader:test", "https://host/a%0D%0Ab", "https://host:0/", @"C:\clip.mp4",
                "https://host/a#fragment", "https://host/a|Header=abc", "https://host/" + new string('a', 4096) }
                .All(v => OnlineFeed.ValidUrl(v) == null), "online subscriptions accept bounded HTTP(S) URLs only");
        var publicList = new Uri("https://media.invalid/channels.m3u");
        check(new[] { "http://localhost/a", "http://192.168.1.1/a", "http://[::1]/a", "http://tv.local/a",
                "http://[::ffff:127.0.0.1]/a", "http://169.254.1.1/a", "https://192.168.1.3:8888/" }
                .All(v => OnlineFeed.Link(publicList, v) == null) &&
            OnlineFeed.Link(publicList, "//cdn.invalid/test.m3u8") == new Uri("https://cdn.invalid/test.m3u8") &&
            OnlineFeed.Link(new Uri("http://192.168.1.20/a"), "http://192.168.1.30/channel") != null,
            "remote lists reject local names and private literals while explicit LAN lists remain usable");

        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var root = new Uri($"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/");
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int loops = 0, unexpected = 0;
        bool leaked = false;
        async Task ServeAsync()
        {
            while (!release.Task.IsCompleted)
            {
                using var socket = await server.AcceptTcpClientAsync().ConfigureAwait(false);
                using var stream = socket.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
                var request = await reader.ReadLineAsync().ConfigureAwait(false);
                if (request == null) continue;
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { Length: > 0 } line)
                    leaked |= line.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase) ||
                        line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase);
                string status = "200 OK", headers = "", body = "";
                string path = request.Split(' ')[1];
                switch (path)
                {
                    case "/redirect":
                        status = "302 Found"; headers = "Location: /a/list.m3u\r\nSet-Cookie: id=test; Path=/\r\n"; break;
                    case "/a/list.m3u":
                        body = "\uFEFF#EXTM3U\n#EXTINF:-1 tvg-name=\"Fallback\" group-title = \"城市, 新闻\",本地, 台\n" +
                            "#EXTVLCOPT:http-referrer=https://ignored.invalid\nlive.M3U8?quality=high\n" +
                            "#EXTINF:-1 tvg-name='频道二',\n#EXTGRP:综合\n../stream\n#EXTINF:-1,无效\n" +
                            "file:///C:/local.mp4\njavascript:alert(1)\nhttps://name:pass@host/a.mp4\nmore.m3u\n"; break;
                    case "/master.m3u8":
                    case "/watch?quality=best":
                        body = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=640000\n1.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=1280000\n2.m3u8"; break;
                    case "/vod":
                        body = "#EXTM3U\n#EXT-X-TARGETDURATION:8\n#EXTINF:8,\npart.ts\n#EXT-X-ENDLIST"; break;
                    case "/movies":
                        body = "#EXTM3U\n#EXTINF:-1 group-title=\"样片\",短片\nclip.mp4\n/series.m3u8\n/another.m3u\n"; break;
                    case "/config":
                        body = "{\"spider\":\"plugin.jar\",\"sites\":[{\"name\":\"示例\",\"type\":1,\"api\":\"/api?cat=1&pg=1\"}," +
                            "{\"name\":\"插件\",\"type\":3,\"api\":\"/plugin.js\"},{\"name\":\"无效\",\"type\":\"1\",\"api\":\"file:///local\"}]}";
                        break;
                    case "/api?cat=1&pg=1":
                    case "/api?cat=1&wd=%E5%BD%B1%20%26%20A%2BB":
                        body = "{\"page\":1,\"pagecount\":\"2\",\"list\":[{\"vod_name\":\"影集\",\"type_name\":\"电视剧\",\"vod_id\":81}]}"; break;
                    case "/api?cat=1&ac=detail&ids=81":
                        body = "{\"list\":[{\"vod_name\":\"影集\",\"vod_play_from\":\"甲$$$乙\"," +
                            "\"vod_play_url\":\"第1集$one.m3u8#第2集$two.mp4$$$无效$javascript:void(0)#第1集$/alt.mp4\"}]}"; break;
                    case "/api?cat=1&pg=2":
                        body = "{\"page\":2,\"pagecount\":2,\"list\":[{\"vod_name\":\"单片\",\"vod_play_url\":\"film.mp4\"}]}"; break;
                    case "/invalid": body = "{\"sites\":[{\"type\":3,\"api\":\"/plugin.js\"},{\"type\":1,\"api\":\"/plugin.jar\"}]}"; break;
                    case "/empty": body = "<html>error</html>"; break;
                    case "/bad-json": body = "{\"list\":"; break;
                    case "/bad-url": status = "302 Found"; headers = "Location: file:///C:/secret.mp4\r\n"; break;
                    case "/loop": loops++; status = "307 Temporary Redirect"; headers = "Location: /loop\r\n"; break;
                    case "/large": headers = "Content-Length: 9999999\r\n"; break;
                    case "/items": body = "#EXTM3U\n" + string.Concat(Enumerable.Repeat("m.mp4\n", 10001)); break;
                    case "/wait": headers = "Content-Length: 10\r\n"; break;
                    case "/error?key=private": status = "403 Forbidden"; break;
                    default: unexpected++; status = "404 Not Found"; break;
                }
                byte[] packet = Encoding.UTF8.GetBytes($"HTTP/1.1 {status}\r\nConnection: close\r\n{headers}\r\n{body}");
                await stream.WriteAsync(packet, 0, packet.Length).ConfigureAwait(false);
                if (path == "/wait")
                {
                    pending.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);
                }
            }
        }

        var serving = ServeAsync();
        Task<IReadOnlyList<OnlineEntry>> Read(string path, bool live = false, CancellationToken token = default) =>
            OnlineFeed.LoadAsync(new Uri(root, path), live, token);
        try
        {
            var channels = await Read("redirect", true);
            check(channels.Count == 2 && channels[0].Title == "本地, 台" && channels[0].Group == "城市, 新闻" &&
                channels[0].Url == new Uri(root, "a/live.M3U8?quality=high") &&
                channels[1].Title == "频道二" && channels[1].Group == "综合" && channels[1].Url == new Uri(root, "stream"),
                "IPTV resolves relative channels against final URL and handles quoted commas, EXTGRP and BOM");
            var hls = (await Read("master.m3u8", true)).Single();
            var vod = (await Read("vod")).Single();
            check(hls.Url == new Uri(root, "master.m3u8") && vod.Url == new Uri(root, "vod") && !hls.IsFolder && !vod.IsFolder,
                "HLS manifests stay playable as a whole without listing individual variants or segments");
            var master = (await Read("watch?quality=best", true)).Single();
            check(hls.IsHls && vod.IsHls && master.IsHls && master.Url == new Uri(root, "watch?quality=best") &&
                channels[0].IsHls && !channels[1].IsHls,
                "TV cast recognizes extensionless HLS manifests and mixed-case playlist paths without guessing live formats");
            var imported = OnlineFeed.Imported("https://cdn.invalid/live.m3u8?v=2\nhttps://cdn.invalid/stream?name=hls.m3u8",
                true, default);
            check(imported.Count == 2 && imported[0].IsHls && !imported[1].IsHls,
                "imported channels preserve HLS metadata from the path, never the query");
            var mp4 = (await Read("clip.MP4?key=private")).Single();
            var encoded = (await Read("watch%3Fkey%3Dprivate.mp4")).Single();
            check(!mp4.IsHls && encoded.Title == "在线视频", "encoded URL parameters are not displayed as fallback titles");
            var movies = await Read("movies");
            check(mp4.Title == "clip.MP4" && movies.Count == 2 && movies[0].Group == "样片" && movies[0].Title == "短片",
                "direct MP4 and M3U movies keep playable URLs without displaying queries or recursive lists");
            var site = (await Read("config")).Single();
            check(site.IsFolder && site.IsSite && site.Title == "示例", "TVBox exposes data-only Type 1 sites");
            var catalog = await OnlineFeed.LoadAsync(site.Url, false, default);
            check(catalog.Count == 2 && catalog.All(m => m.IsFolder && !m.IsSite) && catalog[0].Group == "电视剧",
                "Type 1 catalogs navigate to detail by id and preserve pagination");
            var search = OnlineFeed.SiteSearch(site.Url, " 影 & A+B ")!;
            check(search.Query == "?cat=1&wd=%E5%BD%B1%20%26%20A%2BB" &&
                OnlineFeed.SiteSearch(search, "new")?.Query == "?cat=1&wd=new" &&
                OnlineFeed.SiteSearch(site.Url, " ") == null && OnlineFeed.SiteSearch(new Uri("file:///C:/a"), "x") == null,
                "site search replaces only navigation keys and escapes UTF-8 input");
            var results = await OnlineFeed.LoadAsync(search, false, default);
            check(results[0].Url == catalog[0].Url && results[1].Url.Query == search.Query + "&pg=2",
                "search results retain the keyword on page turns but not on detail requests");
            var episodes = await OnlineFeed.LoadAsync(catalog[0].Url, false, default);
            var next = await OnlineFeed.LoadAsync(catalog[1].Url, false, default);
            check(episodes.Count == 3 && episodes[1].Title == "第2集" && episodes[2].Group == "乙" &&
                !episodes.Any(e => e.IsFolder) && next.Single().Url == new Uri(root, "film.mp4"),
                "Type 1 direct movies and grouped episodes resolve without running providers");
            check(episodes[0].Title == "第1集" && episodes[0].IsHls && !episodes[1].IsHls &&
                !episodes[2].IsHls && !site.IsHls, "Type 1 TV cast retains each episode's title and selected source format");
            check(catalog[0].Page == 1 && !catalog[0].IsPage && catalog[1].IsPage &&
                next[0].Page == 2 && next[0].PageCount == 2 && !next[0].IsPage &&
                OnlineFeed.SitePage(next[0].Url, 0) == null && OnlineFeed.SitePage(catalog[0].Url, 2) == null &&
                OnlineFeed.SitePage(new Uri(root, "api?cat=1&%70g=2&wd=hi"), 1)?.Query == "?cat=1&wd=hi&pg=1",
                "page controls retain filters, bound page numbers and work on the final page");
            var directApi = new Uri("https://example.org/api.php/provide/vod/?ac=list");
            var page = OnlineFeed.Parse(directApi,
                "{\"pagecount\":5,\"list\":[{\"vod_id\":17,\"vod_name\":\"海风\",\"vod_play_url\":\"film.mp4\"}]}",
                false, default);
            check(page[0].IsFolder && page[0].Page == 1 && page[0].PageCount == 5 && page[1].IsPage,
                "explicit catalog requests never expand episode links in search results");
            var selected = OnlineFeed.Parse(page[0].Url,
                "{\"list\":[{\"vod_id\":5,\"vod_play_url\":\"other.mp4\"},{\"vod_id\":17,\"vod_play_url\":\"a.mp4#b.mp4\"}]}",
                false, default, cinemaDetail: true);
            check(selected.Count == 2 && selected.All(i => i.IsEpisode) && selected[1].Title == "第 2 集" &&
                selected[0].Url.AbsolutePath.EndsWith("/a.mp4") && !movies[0].IsEpisode,
                "cinema episode details only expand the selected record, even without a display title");
            const string noId = "{\"list\":[{\"vod_play_url\":\"legacy.mp4\"}]}";
            check(OnlineFeed.Parse(page[0].Url, noId, false, default).Single().IsEpisode,
                "traditional lists still accept a single detail with a missing ID");
            foreach (var body in new[] { noId, "{\"list\":[{\"vod_id\":5,\"vod_play_url\":\"other.mp4\"}]}" })
            {
                bool mismatched = false;
                try { OnlineFeed.Parse(page[0].Url, body, false, default, cinemaDetail: true); }
                catch (InvalidDataException) { mismatched = true; }
                check(mismatched, "cinema details require an exact title ID");
            }
            try
            {
                await OnlineFeed.CinemaEpisodesAsync(new Uri("https://127.0.0.1/api.php/provide/vod/?ac=detail&ids=17"), default);
                check(false, "cinema details must reject local addresses");
            }
            catch (InvalidDataException) { }
            foreach (string path in new[] { "invalid", "empty", "bad-json", "bad-url", "loop", "large", "items", "error?key=private" })
            {
                bool rejected = false;
                try { await Read(path); }
                catch (InvalidDataException e) { rejected = !e.Message.Contains("private"); }
                check(rejected, "reject invalid feed without disclosing address: " + path.Split('?')[0]);
            }
            check(!leaked && unexpected == 0 && loops == 4, "bounded redirects, no cookies, no implicit subrequests");

            using var cancel = new CancellationTokenSource();
            var loading = Read("wait", token: cancel.Token);
            await Task.WhenAny(pending.Task, loading, Task.Delay(4000));
            cancel.Cancel();
            bool cancelled = false;
            if (await Task.WhenAny(loading, Task.Delay(4000)) == loading)
            {
                try { await loading; }
                catch (OperationCanceledException) { cancelled = true; }
            }
            check(pending.Task.IsCompleted && cancelled, "cancel a subscription while waiting for its response body");
        }
        finally
        {
            release.TrySetResult(true);
            server.Stop();
            try { await serving; }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException) { }
        }
    }
}
