using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace MiTVCast.Tests;

internal static class CinemaCatalogTests
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var a = new OnlineSubscription("A", new Uri("https://a.example/api.php/provide/vod/?ac=list&pg=3&t=71&year=2011&area=x&tag=1"));
        var b = new OnlineSubscription("B", new Uri("https://b.example/api.php/provide/vod/"));
        var requests = new ConcurrentBag<Uri>();
        int now = DateTime.Now.Year;
        static string? Param(Uri url, string key) => OnlineFeed.Parameter(url, key);
        static Task<byte[]> Json(object body) =>
            Task.FromResult(Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(body)));
        Task<byte[]> Fetch(Uri url, CancellationToken ct)
        {
            requests.Add(url);
            bool first = url.Host == "a.example";
            int leaf = first ? 7 : 20;
            if (Param(url, "ac") == "list") return Json(new { @class = new[]
            {
                new { type_id = 1, type_pid = 0, type_name = "电影片" },
                new { type_id = leaf, type_pid = 1, type_name = "动作片" },
                new { type_id = 9, type_pid = 1, type_name = "电影解说" },
                new { type_id = 10, type_pid = 1, type_name = "记录片" }
            } });
            if (Param(url, "year") == now.ToString()) return Json(new { list = Array.Empty<object>() });
            bool page2 = Param(url, "pg") == "2";
            var rows = new List<object>();
            if (!page2) rows.Add(new
            {
                vod_name = first ? $"麦田（{now - 1}）" : "麦田", vod_id = first ? "100" : "200",
                vod_year = now - 1, type_id = leaf, type_name = "动作片", vod_douban_id = 92,
                vod_douban_score = first ? 0 : 8.2, vod_score = 10, vod_area = "中国大陆",
                vod_pic = first ? "http://127.0.0.1/x" : "/p.jpg", vod_content = first ? "暂无介绍" : "<p>风起&nbsp; 田野</p>"
            });
            rows.Add(new { vod_id = "2", vod_name = page2 ? "一集" : "旧作", vod_year = page2 ? now - 1 : now - 2,
                type_id = leaf, type_name = "动作片", vod_area = "大陆", vod_score = "9.5" });
            return Json(new { list = rows, pagecount = first ? "2" : "1" });
        }

        var catalog = new CinemaCatalog(new[] { a, b }, Fetch);
        var ct = CancellationToken.None;
        check((await catalog.GenresAsync("电影", ct)).SequenceEqual(new[] { "动作片" }) &&
            (await catalog.GenresAsync("纪录片", ct)).Single() == "纪录片", "discover eligible leaf categories");
        var home = await catalog.HomeAsync("电影", ct);
        check(!home.HasMore && home.Items.Count == 2 && requests.Count == 4 &&
            requests.Any(u => Param(u, "t") == "7" && Param(u, "tag") == "1" && Param(u, "year") == null) &&
            requests.Any(u => Param(u, "t") == "20"), "independent leaf IDs, preserve subscription query");
        var query = catalog.Query("电影", "动作片", null, "中国大陆", false, "");
        var page = await catalog.NextAsync(query, ct);
        var item = page.Items.Single();
        check(page.HasMore && item.Year == now - 1 && item.Variants.Count == 2 && item.Rating == 8.2 &&
            item.Poster?.AbsoluteUri == "https://b.example/p.jpg" && item.Overview == "风起 田野" &&
            requests.Any(u => Param(u, "area") == "大陆" && Param(u, "year") == now.ToString()),
            "skip empty year, merge editions, prefer safe metadata");
        check(item.Variants.All(v => Param(v.Url, "ids") == v.DetailId && Param(v.Url, "year") == null &&
            Param(v.Url, "pg") == null && Param(v.Url, "t") == null), "detail without stale filters");
        var next = await catalog.NextAsync(query, ct);
        check(next.Items.Count == 2 && next.Items.Any(x => x.Title == "一集" && x.Rating == null) &&
            requests.Count(u => Param(u, "pg") == "2") == 1, "advance unexhausted leaves only");
        var found = await catalog.NextAsync(catalog.Query("", "", null, "", false, "麦田"), ct);
        check(found.Items.Single().Variants.Count == 2 && requests.Count(u => Param(u, "wd") == "麦田") == 2,
            "ignore unrelated server search hits");
        var restored = await catalog.ResolveAsync(new CinemaTitle { Variants = new() { item.Variants[0] } }, ct);
        check(restored.Variants.Count == 2 && requests.Any(u => Param(u, "ids") == "100"),
            "rebuild saved variants and find alternative provider");
        var season = new CinemaTitle { Title = "海边 第一季", Douban = 23 };
        check(!season.Matches(new CinemaTitle { Title = "海边 第二季", Douban = 23 }) &&
            !season.Matches(new CinemaTitle { Title = "海边 第一季（粤语）", Douban = 23 }) &&
            !new CinemaTitle { Title = "山", Year = now, Douban = 1 }.Matches(
                new CinemaTitle { Title = "山", Year = now, Douban = 2 }), "keep seasons, dubs and conflicting IDs apart");

        var partial = await new CinemaCatalog(new[] { a, b }, (u, token) =>
            u.Host == "a.example" ? throw new InvalidDataException() : Fetch(u, token)).HomeAsync("电影", ct);
        check(partial.Items.Count == 2 && partial.Failed == 1, "partial failures preserve available providers");
        try { await catalog.NextAsync(query, new CancellationToken(true)); check(false, "query should cancel"); }
        catch (OperationCanceledException) { }
        var site = new VodSite(a);
        var parser = new JavaScriptSerializer();
        var picture = new byte[] { 255, 216, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
        int loads = 0;
        var relay = new CinemaRelayCatalog(new[] { site }, (url, poster, token) =>
        {
            loads++;
            if (poster)
            {
                check(url.AbsoluteUri == "https://a.example/poster.jpg", "poster is bound to a listed address");
                return Task.FromResult(picture);
            }
            check(url.Host == "a.example" && Param(url, "tag") == "1", "relay uses its own local subscription");
            return Json(new { list = new[] { new
            {
                vod_id = 42, vod_name = "测试", type_name = "剧情片", vod_pic = "/poster.jpg", extra = "hidden",
                vod_play_url = "正片$https://cdn.example/v.mp4#忽略$https://cdn.example/b.mp4?password=hidden"
            } } });
        });
        string detail = parser.Serialize(new { ac = "detail", ids = "42" });
        using var hash = System.Security.Cryptography.SHA256.Create();
        string pictureKey = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes("https://a.example/poster.jpg")))
            .Replace("-", "").ToLowerInvariant();
        string posterRequest = parser.Serialize(new { poster = pictureKey });
        foreach (var denied in new[] { detail, posterRequest, parser.Serialize(new { ac = "list", url = "bad" }),
            parser.Serialize(new { ac = "detail", pg = "0" }) })
        {
            try { await relay.ReadAsync(site.Source, denied, ct); check(false, "reject unoffered request"); }
            catch (InvalidDataException) { }
        }
        check(loads == 0, "no downloads for arbitrary IDs, pictures or parameters");
        var listing = Encoding.UTF8.GetString(await relay.ReadAsync(site.Source,
            parser.Serialize(new { ac = "detail", pg = "1", t = "7" }), ct));
        check(listing.Contains("poster.jpg") && !listing.Contains("hidden") && !listing.Contains("vod_play"),
            "relay listings exclude playback URLs and unrelated fields");
        var selected = Encoding.UTF8.GetString(await relay.ReadAsync(site.Source, detail, ct));
        check(selected.Contains("v.mp4") && !selected.Contains("hidden"), "relay filters credential-bearing media");
        check((await relay.ReadAsync(site.Source, posterRequest, ct)).SequenceEqual(picture), "retrieve granted poster");
        try { await CinemaCatalog.PosterAsync(new Uri("http://127.0.0.1/a.jpg"), ct); check(false, "local poster"); }
        catch (InvalidDataException) { }
    }
}
