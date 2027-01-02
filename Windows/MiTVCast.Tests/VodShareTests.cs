using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using Fields = System.Collections.Generic.Dictionary<string, object>;

namespace MiTVCast.Tests;

internal static class VodShareTests
{
    private static readonly Uri Api = new("https://catalog.example/api.php/provide/vod/?ac=list&pg=1");
    private const string Digest = "80865e302fe92d87b56121a3d945cb780c7bcf20cae9f98cf618cc390d711ff4";
    private static readonly Uri Detail = new("https://catalog.example/api.php/provide/vod/?ac=detail&ids=private42");
    private static readonly OnlineSubscription Source = new("测试", Api);
    private static readonly OnlineSubscription Other = new("其他", new Uri("https://other.example/api.php/provide/vod"));
    private static readonly JavaScriptSerializer Json = new();

    private static Fields Read(string text) => (Fields)Json.DeserializeObject(text);
    private static Fields[] Rows(Fields page) => ((object[])page["rows"]).Cast<Fields>().ToArray();
    private static string Hello(string id) => Json.Serialize(new { op = "hello", version = 1, receiverID = id, vodCatalog = 1 });

    internal static async Task RunAsync(string folder, Action<bool, string> check)
    {
        check(new VodSite(Source).Source == Digest && VodShare.Eligible(Other) &&
            new VodSite(new OnlineSubscription(Api.AbsoluteUri, Api)).Name == "影视订阅",
            "VOD source hashes match TV and Mac; never use an API URL as the offer name");
        check(new[] {
            "https://catalog.example/test.mp4", "https://catalog.example/x.m3u",
            "https://catalog.example/api.php/provide/vod/?x=1;%70assword=secret",
            "https://catalog.example/api.php/provide/vod/?a=1&API_KEY=secret",
            "http://catalog.example/api.php/provide/vod/", "https://127.0.0.1/api.php/provide/vod",
            "https://10.0.0.1/api.php/provide/vod", "https://tv.lan/api.php/provide/vod",
            "https://catalog.example/api.php/provide/vod/config.json"
        }.All(url => !VodShare.Eligible(new OnlineSubscription("订阅", new Uri(url)))) &&
            !VodShare.Eligible(new OnlineSubscription("本机片单", Guid.NewGuid(), "test")),
            "TV catalog sharing requires a direct public HTTPS API without credentials");
        await CheckRedirectsAsync(check);
        await CheckSizeAsync(check);

        var dir = Directory.CreateDirectory(Path.Combine(folder, Guid.NewGuid().ToString("N"))).FullName;
        var path = Path.Combine(dir, "vod-share.bin");
        var store = new OnlineSubscriptions(dir, false);
        store.Save(new[] { Source, Other });
        using var tv = new SocketTV();
        using var moved = new SocketTV();
        var requests = new ConcurrentQueue<Uri>();
        const string movie = "https://media.example/video.m3u8?expires=123&token=A%2FB";
        Task<IReadOnlyList<OnlineEntry>> Load(Uri url, CancellationToken token)
        {
            requests.Enqueue(url);
            if (url != Api && url != Detail) throw new IOException("unexpected provider URL");
            var body = url == Api ? Json.Serialize(new { page = 1, pagecount = 3, list = new[]
            {
                new { vod_id = "private42", vod_name = "一部电影", type_name = "电影", vod_play_url = movie },
                new { vod_id = "../", vod_name = "无效", type_name = "电影", vod_play_url = "" }
            } }) : Json.Serialize(new { list = new[]
            {
                new { vod_id = "wrong", vod_play_url = "无关$https://media.example/other.mp4" },
                new { vod_id = "private42", vod_play_url = "正片$" + movie +
                    "#凭据$https://media.example/show.mp4?x=1;%55ser=test#本机$https://127.0.0.1/test.mp4" +
                    "#列表$https://media.example/list.m3u#非加密$http://media.example/video.mp4" }
            } });
            return Task.FromResult(OnlineFeed.Parse(url, body, false, token, forVodShare: true));
        }

        async Task MustClose(SocketTV.Connection client)
        {
            try { await client.ReadAsync(); throw new Exception("Unexpected VOD offer"); }
            catch (IOException) { }
        }

        async Task<Fields[]> Browse(SocketTV.Connection client, string source, string id)
        {
            string requestId = Guid.NewGuid().ToString("D");
            await client.SendAsync(new { op = "vodBrowse", source, id, requestId });
            var page = Read(await client.ReadAsync());
            var rows = Rows(page);
            check(page.Count == 5 && (string)page["op"] == "vodPage" && (string)page["requestId"] == requestId &&
                (int)page["offset"] == 0 && (int)page["total"] == rows.Length,
                "VOD response is scoped to the active request and contains only page fields");
            return rows;
        }

        foreach (bool mismatch in new[] { true, false })
        {
            using var rejected = new VodShare(dir, () => { }, Load);
            rejected.Update(new[] { tv.Target }, true, false);
            rejected.Start(tv.Target, new[] { Source });
            using var client = await tv.AcceptAsync(mismatch ? Hello(moved.ID) : null);
            await MustClose(client);
            check(!rejected.Online && requests.IsEmpty,
                "VOD does not disclose an offer before a matching TV and capability are confirmed");
            rejected.Stop();
        }
        using (var share = new VodShare(dir, () => { }, Load))
        {
            share.Update(new[] { tv.Target }, false, false);
            share.Start(tv.Target, new[] { Source });
            check(!share.Enabled && !File.Exists(path), "disabled LAN prevents granting TV catalog access");
            share.Update(new[] { tv.Target }, true, false);
            share.Start(tv.Target, new[] { Source });
            using var client = await tv.AcceptAsync(Hello(tv.ID.ToUpperInvariant()));
            var offer = Read(await client.ReadAsync());
            check(offer.Count == 4 && (string)offer["op"] == "vodOffer" && (string)offer["name"] == "测试" &&
                (string)offer["source"] == Digest && (string)offer["deviceId"] == File.ReadAllText(Path.Combine(dir, "device.id")) &&
                requests.IsEmpty, "offer shares only the selected subscription with the existing installation ID, without fetching it");
            await client.SendAsync(new { op = "state", state = "PLAYING" });
            check((await Browse(client, Api.AbsoluteUri, "")).Length == 0 &&
                (await Browse(client, new VodSite(Other).Source, "")).Length == 0 &&
                (await Browse(client, Digest, "private42")).Length == 0 && requests.IsEmpty,
                "VOD rejects arbitrary addresses, unselected sources and provider IDs without network requests");
            var title = (await Browse(client, Digest, "")).Single();
            var key = (string)title["id"];
            check(title.Count == 3 && TVMessage.IsID(key) && (string)title["title"] == "一部电影" &&
                (string)title["group"] == "电影" && requests.SequenceEqual(new[] { Api }),
                "VOD listing only returns opaque keys with safe display labels");
            var episode = (await Browse(client, Digest, key)).Single();
            check(episode.Count == 3 && (string)episode["url"] == movie && (string)episode["title"] == "正片" &&
                (string)episode["group"] == "线路 1" &&
                requests.SequenceEqual(new[] { Api, Detail }), "detail shares only the selected episode and safe HTTPS playback link");
            await Browse(client, Digest, "");
            check((await Browse(client, Digest, key)).Length == 0 && requests.Count == 3, "a new listing invalidates old keys");
            share.Update(Array.Empty<Renderer>(), false, false);
            await MustClose(client);
            check(share.Enabled && !share.Online && File.Exists(path), "disabling LAN closes the VOD socket and keeps consent");
        }

        using var restored = new VodShare(dir, () => { }, Load);
        var target = moved.Target.WithID(tv.ID);
        store.Save(new[] { new OnlineSubscription("新名称", Api), Other });
        restored.Update(new[] { target }, true, false);
        using var second = await moved.AcceptAsync(Hello(tv.ID));
        var renamed = Read(await second.ReadAsync());
        check((string)renamed["name"] == "新名称" && (string)renamed["source"] == Digest,
            "reopening follows the same TV after an address change and retains only the selected API");
        store.Save(new[] { Other });
        restored.ReloadSources();
        await MustClose(second);
        store.Save(new[] { Source, Other });
        restored.ReloadSources();
        check(!restored.Enabled && !restored.Online && !File.Exists(path), "removing and readding a subscription revokes sharing");

        var waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<IReadOnlyList<OnlineEntry>> Slow(Uri url, CancellationToken token)
        {
            using var registration = token.Register(() => cancelled.TrySetResult(true));
            waiting.TrySetResult(true);
            await Task.Delay(5000, token);
            return Array.Empty<OnlineEntry>();
        }
        using var pending = new VodShare(dir, () => { }, Slow);
        pending.Update(new[] { tv.Target }, true, false);
        pending.Start(tv.Target.WithID(moved.ID), new[] { Source });
        check(!pending.Enabled, "a stale receiver choice cannot be used for sharing");
        pending.Start(tv.Target, new[] { Source });
        using var slow = await tv.AcceptAsync(Hello(tv.ID));
        await slow.ReadAsync();
        await slow.SendAsync(new { op = "vodBrowse", source = Digest, id = "", requestId = Guid.NewGuid().ToString("D") });
        if (await Task.WhenAny(waiting.Task, Task.Delay(3000)) != waiting.Task)
            throw new TimeoutException("No pending catalog request");
        pending.Stop();
        await MustClose(slow);
        check(cancelled.Task.IsCompleted && !pending.Enabled && !pending.Online && !File.Exists(path),
            "stopping catalog sharing cancels the pending request and forgets the TV without touching playback");
    }

    private static async Task CheckRedirectsAsync(Action<bool, string> check)
    {
        foreach (var slash in new[] { "", "/" })
        {
            const string endpoint = "https://catalog.example/prefix/api.php/provide/vod";
            var source = new Uri(endpoint + slash + "?cat=one&ac=list&pg=2");
            var redirected = new Uri(endpoint + (slash == "" ? "/" : "") + "?cat=other&ac=list");
            var site = new VodSite(new OnlineSubscription("订阅", source));
            Uri? detail = null;
            var catalog = new VodCatalog(new[] { site }, (url, token) =>
            {
                if (url == source)
                    return Task.FromResult(OnlineFeed.Parse(redirected,
                        "{\"list\":[{\"vod_id\":12,\"vod_name\":\"电影\"}]}", false, token, forVodShare: true));
                detail = url;
                return Task.FromResult<IReadOnlyList<OnlineEntry>>(Array.Empty<OnlineEntry>());
            });
            var lookup = await catalog.PageAsync(site.Source, "", Guid.NewGuid().ToString("D"), default);
            string id = (string)Rows(Read(Encoding.UTF8.GetString(lookup.Single()))).Single()["id"];
            await catalog.PageAsync(site.Source, id, Guid.NewGuid().ToString("D"), default);
            check(detail?.AbsoluteUri == endpoint + slash + "?cat=one&ac=detail&ids=12",
                "VOD detail stays on the authorized API and query across slash redirects");
        }
    }

    private static async Task CheckSizeAsync(Action<bool, string> check)
    {
        var title = new string('影', 120);
        var large = new Uri("https://media.example/video.mp4?expires=" + new string('1', 4000));
        var catalog = new VodCatalog(new[] { new VodSite(Source) }, (url, _) =>
            Task.FromResult<IReadOnlyList<OnlineEntry>>(Enumerable.Repeat(url == Api
                ? new OnlineEntry(title, "", Detail, isFolder: true)
                : new OnlineEntry(title, "", large, isEpisode: true), 501).ToArray()));
        var request = Guid.NewGuid().ToString("D");
        var frames = await catalog.PageAsync(Digest, "", request, CancellationToken.None);
        var keys = new HashSet<string>();
        foreach (var frame in frames)
        {
            var page = Read(Encoding.UTF8.GetString(frame));
            var rows = Rows(page);
            if (frame.Length > 65536 || (int)page["total"] != 500 || (int)page["offset"] != keys.Count || rows.Length > 8)
                throw new Exception("Invalid batch");
            foreach (var row in rows) keys.Add((string)row["id"]);
        }
        check(frames.Count == 63 && keys.Count == 500, "VOD batches 500 unique TV entries at most eight per frame");
        var oversize = await catalog.PageAsync(Digest, keys.First(), request, CancellationToken.None);
        check(Rows(Read(Encoding.UTF8.GetString(oversize.Single()))).Length == 0, "VOD rejects oversized replies before sending any rows");
    }
}
