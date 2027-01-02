using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Fields = System.Collections.Generic.Dictionary<string, object>;

namespace MiTVCast;

internal sealed class CinemaBatch
{
    internal List<CinemaTitle> Items = new();
    internal bool HasMore;
    internal int Failed;
}

// Each provider's leaf categories have their own IDs, page counts and cursors.
internal sealed class CinemaQuery
{
    internal string Section = "", Genre = "", Area = "", Search = "";
    internal bool Recent;
    internal int? Year;
    internal bool ByYear => !Recent && Year == null && Search.Length == 0 && Section.Length > 0;
    internal List<CinemaCatalog.Feed>? Initial, Pending;
    internal int? CursorYear;
    internal List<CinemaTitle> Items = new();
    internal HashSet<string> Failures = new();
}

internal sealed class CinemaCatalog
{
    private readonly VodSite[] sites;
    private readonly Func<Uri, CancellationToken, Task<byte[]>> fetch;
    private readonly SemaphoreSlim budget = new(5);
    private readonly SemaphoreSlim discovery = new(1);
    private List<Feed>? directory;
    private DateTime expires;
    private HashSet<string> unavailable = new();

    internal CinemaCatalog(IEnumerable<OnlineSubscription> sources,
        Func<Uri, CancellationToken, Task<byte[]>>? fetch = null)
    {
        sites = sources.Where(VodShare.Eligible).Select(s => new VodSite(s)).GroupBy(s => s.Source)
            .Select(g => g.First()).ToArray();
        this.fetch = fetch ?? ((url, ct) => OnlineFeed.CinemaBytesAsync(url, false, ct));
    }

    internal static string SourceId(OnlineSubscription source) => new VodSite(source).Source;
    internal static Task<byte[]> PosterAsync(Uri url, CancellationToken ct) =>
        OnlineFeed.CinemaBytesAsync(url, true, ct);

    internal sealed class Feed
    {
        internal readonly VodSite Site;
        internal readonly string Genre, Section;
        internal readonly int Type, Page;

        internal Feed(VodSite site, int type = 0, string genre = "", string section = "", int page = 1)
        {
            Site = site;
            Type = type;
            Genre = genre;
            Section = section;
            Page = page;
        }

        internal Uri Address(CinemaQuery? query = null, int? year = null, string? detail = null)
        {
            string parameters;
            if (detail != null) parameters = "ac=detail&ids=" + Uri.EscapeDataString(detail);
            else if (query == null) parameters = "ac=list&pg=1";
            else
            {
                parameters = $"ac=detail&pg={Page}";
                if (Type > 0) parameters += $"&t={Type}";
                if (year.HasValue) parameters += $"&year={year}";
                if (query.Area.Length > 0) parameters += "&area=" + Uri.EscapeDataString(query.Area);
                if (query.Search.Length > 0) parameters += "&wd=" + Uri.EscapeDataString(query.Search);
            }
            return OnlineFeed.WithQuery(Site.Url, parameters, "pg", "wd", "ids", "ac", "t", "year", "area")
                ?? throw InvalidCatalog();
        }
    }

    private static InvalidDataException InvalidCatalog() => new("无法读取影视目录，请检查来源或稍后重试。");

    private async Task<Fields?> ReadAsync(Uri url, CancellationToken ct)
    {
        await budget.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var bytes = await fetch(url, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (bytes.Length > OnlineFeed.MaxBytes) return null;
            var json = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
            var parser = new JavaScriptSerializer { MaxJsonLength = OnlineFeed.MaxBytes, RecursionLimit = 16 };
            return parser.DeserializeObject(json) as Fields;
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or InvalidDataException or
            InvalidOperationException or ArgumentException or FormatException or OverflowException or
            System.Net.Http.HttpRequestException or WebException or OperationCanceledException or TimeoutException)
        { return null; }
        finally { budget.Release(); }
    }

    internal static string Text(Fields row, string key, int limit = 160)
    {
        if (!row.TryGetValue(key, out var value)) return "";
        string text = value switch
        {
            string s => s,
            int or long or double or decimal => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
            _ => ""
        };
        if (text.Length > limit) text = text.Substring(0, char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit);
        return new string(text.Where(c => !char.IsControl(c) && c is not (>= '\u202a' and <= '\u202e')).ToArray()).Trim();
    }

    private static int Number(Fields row, string key) => int.TryParse(Text(row, key), out var result) ? result : 0;

    private static string Classify(string type) => type switch
    {
        "记录片" or "纪录片" or "纪录" => "纪录片",
        "体育" or "体育赛事" or "足球" or "篮球" or "网球" or "斯诺克" => "体育",
        "短剧" or "短剧大全" or "AI漫剧" or "重生民国" or "穿越年代" or "现代言情" or "反转爽文" or
        "女恋总裁" or "闪婚离婚" or "都市脑洞" or "古装仙侠" => "短剧",
        "预告片" or "电影解说" => "",
        _ when type.Contains("动漫") => "动漫",
        _ when type.Contains("综艺") => "综艺",
        _ when type.EndsWith("剧") => "电视剧",
        _ when type == "电影" || type.EndsWith("片") => "电影",
        _ => ""
    };

    private async Task<List<Feed>?> DiscoverAsync(VodSite site, CancellationToken ct)
    {
        var data = await ReadAsync(new Feed(site).Address(), ct).ConfigureAwait(false);
        if (data == null || !data.TryGetValue("class", out var values) || values is not object[] rows ||
            rows.Length is 0 or > 512) return null;
        var names = new SortedDictionary<int, string>();
        var parents = new Dictionary<int, int>();
        foreach (var row in rows.OfType<Fields>())
        {
            int id = Number(row, "type_id");
            if (id <= 0) continue;
            names[id] = Text(row, "type_name");
            parents[id] = Number(row, "type_pid");
        }
        var groups = new HashSet<int>(parents.Values);
        var result = new List<Feed>();
        foreach (var pair in names)
        {
            string name = pair.Value == "记录片" ? "纪录片" : pair.Value;
            if (groups.Contains(pair.Key) || name is "" or "预告片" or "电影解说") continue;
            string section = Classify(name);
            if (section == "" && names.TryGetValue(parents[pair.Key], out var parent)) section = Classify(parent);
            if (section.Length > 0) result.Add(new Feed(site, pair.Key, name, section));
        }
        return result.Count == 0 ? null : result;
    }

    private async Task<List<Feed>> DirectoryAsync(string section, CancellationToken ct)
    {
        await discovery.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (directory == null || DateTime.UtcNow >= expires)
            {
                var lists = await Task.WhenAll(sites.Select(s => DiscoverAsync(s, ct))).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                unavailable = new HashSet<string>(sites.Where((s, i) => lists[i] == null).Select(s => s.Source));
                directory = lists.Where(l => l != null).SelectMany(l => l!).ToList();
                expires = DateTime.UtcNow.AddSeconds(unavailable.Count == 0 ? 60 : 5);
            }
            if (directory.Count == 0 && unavailable.Count > 0) throw InvalidCatalog();
            return directory.Where(f => f.Section == section).ToList();
        }
        finally { discovery.Release(); }
    }

    internal async Task<List<string>> GenresAsync(string section, CancellationToken ct) =>
        (await DirectoryAsync(section, ct).ConfigureAwait(false)).Select(f => f.Genre).Distinct().ToList();

    internal CinemaQuery Query(string section, string genre, int? year, string area, bool recent, string search)
    {
        if (area.Length > 128 || search.Length > 256 || search.Any(char.IsControl))
            throw new InvalidDataException("请缩短搜索关键词。");
        return new CinemaQuery
        {
            Section = section, Genre = genre, Year = year, Recent = recent, Search = search.Trim(),
            Area = area is "中国大陆" or "中国香港" or "中国台湾" ? area.Substring(2) : area
        };
    }

    private static readonly string[] Preferred = { "动作片", "剧情片", "国产剧", "韩国剧", "国产动漫",
        "日韩动漫", "大陆综艺", "日韩综艺", "短剧", "现代言情", "古装仙侠" };

    internal async Task<CinemaBatch> HomeAsync(string section, CancellationToken ct)
    {
        var list = await DirectoryAsync(section, ct).ConfigureAwait(false);
        var query = Query(section, "", null, "", true, "");
        query.Failures.UnionWith(unavailable);
        query.Initial = query.Pending = list.GroupBy(f => f.Site.Source).SelectMany(group =>
            group.OrderBy(f => Array.IndexOf(Preferred, f.Genre) switch { -1 => 99, var n => n }).Take(2)).ToList();
        var batch = await NextAsync(query, ct).ConfigureAwait(false);
        batch.HasMore = false;
        return batch;
    }

    internal async Task<CinemaBatch> NextAsync(CinemaQuery query, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var failures = new HashSet<string>(query.Failures);
        var year = query.CursorYear;
        var initial = query.Initial;
        if (initial == null)
        {
            if (query.Section == "") initial = sites.Select(s => new Feed(s)).ToList();
            else
            {
                var list = await DirectoryAsync(query.Section, ct).ConfigureAwait(false);
                initial = list.Where(f => query.Genre == "" || f.Genre == query.Genre).ToList();
                failures.UnionWith(unavailable);
            }
            year = query.ByYear ? DateTime.Now.Year : query.Year;
        }
        var pending = query.Pending ?? initial;
        var added = new List<CinemaTitle>();
        // Exhaust each leaf for this year before starting the preceding year.
        // Bound empty-year traversal so a sparse catalog stays cancellable.
        for (int pass = 0; pass < 2 && pending.Count > 0; pass++)
        {
            var pages = await Task.WhenAll(pending.Select(f => PageAsync(f, query, year, null, ct))).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (pages.All(p => p == null)) throw InvalidCatalog();
            var next = new List<Feed>();
            for (int i = 0; i < pages.Length; i++)
            {
                var feed = pending[i];
                var page = pages[i];
                if (page == null) { failures.Add(feed.Site.Source); continue; }
                added.AddRange(page.Items);
                if (page.HasMore) next.Add(new Feed(feed.Site, feed.Type, feed.Genre, feed.Section, feed.Page + 1));
            }
            pending = next;
            if (pending.Count == 0 && query.ByYear && year > 1895)
            {
                year--;
                pending = initial;
            }
            if (added.Count > 0 || !query.ByYear) break;
        }
        var result = CinemaTitle.Merged(query.Items.Concat(added), query.Recent);
        ct.ThrowIfCancellationRequested();
        query.Initial = initial;
        query.Pending = pending;
        query.CursorYear = year;
        query.Failures = failures;
        query.Items = result;
        return new CinemaBatch { Items = result, HasMore = pending.Count > 0, Failed = failures.Count };
    }

    internal static bool ValidId(string id) => id.Length is > 0 and <= 128 &&
        id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '-' or '.' or '_');

    internal static string Synopsis(Fields row, string name)
    {
        foreach (string key in new[] { "vod_content", "vod_blurb" })
        {
            string value = WebUtility.HtmlDecode(Text(row, key, 4096));
            value = Regex.Replace(Regex.Replace(value, "<[^>]*>", " "), @"\s+", " ").Trim();
            if (value.Length == 0 || value == name || value.StartsWith("暂无") || value.Contains("://")) continue;
            return value.Length <= 1000 ? value : value.Substring(0, char.IsHighSurrogate(value[999]) ? 999 : 1000);
        }
        return "";
    }

    private async Task<CinemaBatch?> PageAsync(Feed feed, CinemaQuery query, int? year, string? detail,
        CancellationToken ct, bool alternatives = false)
    {
        var data = await ReadAsync(feed.Address(query, year, detail), ct).ConfigureAwait(false);
        if (data == null || !data.TryGetValue("list", out var list) || list is not object[] rows || rows.Length > 10000)
            return null;
        var batch = new CinemaBatch { HasMore = rows.Length > 0 && feed.Page < Math.Min(Number(data, "pagecount"), 10000) };
        string search = alternatives ? "" : CinemaTitle.Normalized(query.Search);
        foreach (var row in rows.OfType<Fields>())
        {
            ct.ThrowIfCancellationRequested();
            var id = Text(row, "vod_id", 129);
            var name = Text(row, "vod_name");
            if (!ValidId(id) || detail != null && detail != id || name.Length == 0 || name.Contains("://") ||
                name.StartsWith("//")) continue;
            var type = Text(row, "type_name");
            string section = feed.Section.Length > 0 ? feed.Section : Classify(type);
            if (section.Length == 0 || query.Section.Length > 0 && query.Section != section ||
                feed.Type > 0 && row.ContainsKey("type_id") && feed.Type != Number(row, "type_id")) continue;
            if (search.Length > 0 && !CinemaTitle.Normalized(name).Contains(search) &&
                !CinemaTitle.Normalized(Text(row, "vod_sub", 512)).Contains(search)) continue;
            int released = Number(row, "vod_year");
            string area = Text(row, "vod_area");
            if (year != null && year != released || !area.Contains(query.Area)) continue;
            double.TryParse(Text(row, "vod_douban_score"), NumberStyles.Float, CultureInfo.InvariantCulture, out var rating);
            long.TryParse(Text(row, "vod_douban_id"), out var db);
            var poster = OnlineFeed.Link(feed.Site.Url, Text(row, "vod_pic", 4096));
            if (poster != null && (OnlineFeed.LocalHost(poster) || !OnlineCast.DirectAddress(poster))) poster = null;
            var variant = new CinemaVariant
            {
                SourceId = feed.Site.Source, DetailId = id, Name = feed.Site.Name, Url = feed.Address(detail: id)
            };
            batch.Items.Add(new CinemaTitle
            {
                Id = variant.SourceId + "/" + id, Title = name, Section = section,
                Genre = feed.Genre.Length > 0 ? feed.Genre : type, Year = released is >= 1800 and <= 2100 ? released : null,
                Area = area, Poster = poster, Overview = Synopsis(row, name), Updated = Text(row, "vod_time"),
                Director = Text(row, "vod_director"), Actors = Text(row, "vod_actor"), Remarks = Text(row, "vod_remarks"),
                Rating = rating is > 0 and <= 10 ? rating : null, Douban = db > 0 ? db : null,
                Language = Text(row, "vod_lang") switch
                {
                    "粤语" or "广东话" => "粤语", "汉语普通话" or "普通话" or "国语" => "国语", _ => ""
                },
                Variants = new List<CinemaVariant> { variant }
            });
        }
        return batch;
    }

    internal async Task<CinemaTitle> ResolveAsync(CinemaTitle title, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var query = Query("", "", null, "", false, "");
        var requested = from v in title.Variants
                        where ValidId(v.DetailId)
                        join site in sites on v.SourceId equals site.Source
                        select (site, v.DetailId);
        // Rebuild detail URLs from the enabled subscriptions, never from an on-disk history entry.
        var pages = await Task.WhenAll(requested.Distinct().Select(pair =>
            PageAsync(new Feed(pair.site), query, null, pair.DetailId, ct))).ConfigureAwait(false);
        var found = CinemaTitle.Merged(pages.Where(p => p != null).SelectMany(p => p!.Items), false)
            .FirstOrDefault(t => t.Matches(title) || t.Variants.Any(a =>
                title.Variants.Any(b => a.SourceId == b.SourceId && a.DetailId == b.DetailId)));
        if (found == null) throw new InvalidDataException("未找到影片，请检查来源后重试。");
        var missing = sites.Where(s => !found.Variants.Any(v => v.SourceId == s.Source)).ToArray();
        if (missing.Length > 0)
        {
            query.Search = found.LookupName;
            var alternatives = await Task.WhenAll(missing.Select(site =>
                PageAsync(new Feed(site), query, null, null, ct, alternatives: true))).ConfigureAwait(false);
            foreach (var item in alternatives.Where(p => p != null).SelectMany(p => p!.Items))
                if (found.Matches(item)) found.Merge(item);
        }
        ct.ThrowIfCancellationRequested();
        return found;
    }
}
