using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using Fields = System.Collections.Generic.Dictionary<string, object>;
using static MiTVCast.CinemaCatalog;

namespace MiTVCast;

// Per TV connection. Only expose filtered catalogue fields. The subscription,
// its query parameters, and any unselected playback links stay on the PC.
internal sealed class CinemaRelayCatalog
{
    private const int Limit = 2 * 1024 * 1024;
    private readonly IReadOnlyList<VodSite> sites;
    private readonly Func<Uri, bool, CancellationToken, Task<byte[]>> fetch;
    private readonly Dictionary<string, Uri> grants = new();
    private readonly Queue<string> order = new();

    internal CinemaRelayCatalog(IReadOnlyList<VodSite> sites,
        Func<Uri, bool, CancellationToken, Task<byte[]>>? fetch = null)
    {
        this.sites = sites;
        this.fetch = fetch ?? OnlineFeed.CinemaBytesAsync;
    }

    private void Grant(string key, Uri url)
    {
        lock (grants)
        {
            if (grants.ContainsKey(key)) return;
            while (order.Count >= 4096) grants.Remove(order.Dequeue());
            grants[key] = url;
            order.Enqueue(key);
        }
    }

    private Uri Granted(string key)
    {
        lock (grants) return grants.TryGetValue(key, out var url) ? url : throw new InvalidDataException();
    }

    private static int Integer(string text, int low, int high) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= low && n <= high
            ? n : throw new InvalidDataException();

    private static string Label(string text) => !text.Contains("://") && !text.StartsWith("//") ? text : "";

    private static readonly string[] TitleFields = { "type_name", "type_id", "vod_name", "vod_year", "vod_area",
        "vod_remarks", "vod_director", "vod_actor", "vod_douban_id", "vod_douban_score", "vod_time", "vod_lang" };

    internal async Task<byte[]> ReadAsync(string source, string query, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var site = sites.FirstOrDefault(s => s.Source == source) ?? throw new InvalidDataException();
        if (Encoding.UTF8.GetByteCount(query) > 2048) throw new InvalidDataException();
        var json = new JavaScriptSerializer { MaxJsonLength = OnlineFeed.MaxBytes, RecursionLimit = 16 };
        if (json.DeserializeObject(query) is not Fields fields || fields.Values.Any(v => v is not string))
            throw new InvalidDataException();
        string Param(string key) => fields.TryGetValue(key, out var v) ? (string)v : "";
        if (fields.Count == 1 && fields.ContainsKey("poster"))
        {
            var picture = Granted(source + "/pic/" + Param("poster"));
            var image = await fetch(picture, true, token).ConfigureAwait(false);
            if (image.Length is < 12 or > Limit || !(image[0] == 0xff && image[1] == 0xd8 ||
                image[0] == 0x89 && Encoding.ASCII.GetString(image, 1, 3) == "PNG" ||
                Encoding.ASCII.GetString(image, 0, 4) == "RIFF" && Encoding.ASCII.GetString(image, 8, 4) == "WEBP"))
                throw new InvalidDataException();
            return image;
        }

        bool directory = Param("ac") == "list";
        string id = Param("ids");
        Uri url;
        if (directory && fields.Keys.All(k => k is "ac" or "pg") && Param("pg") is "" or "1")
            url = new Feed(site).Address();
        else if (Param("ac") == "detail" && fields.Count == 2 && ValidId(id))
            url = Granted(source + "/id/" + id);
        else if (Param("ac") == "detail" && fields.Keys.All(k => k is "ac" or "pg" or "t" or "year" or "wd" or "area"))
        {
            int page = Integer(Param("pg"), 1, 10000);
            int type = fields.ContainsKey("t") ? Integer(Param("t"), 1, int.MaxValue) : 0;
            int? year = fields.ContainsKey("year") ? Integer(Param("year"), 1800, 2100) : null;
            var filter = new CinemaQuery { Search = Param("wd"), Area = Param("area") };
            if (filter.Search.Length > 256 || filter.Area.Length > 128 ||
                (filter.Search + filter.Area).Any(char.IsControl)) throw new InvalidDataException();
            url = new Feed(site, type, page: page).Address(filter, year);
        }
        else throw new InvalidDataException();

        var bytes = await fetch(url, false, token).ConfigureAwait(false);
        var body = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
        var key = directory ? "class" : "list";
        if (json.DeserializeObject(body) is not Fields data || !data.TryGetValue(key, out var value) ||
            value is not object[] rows || rows.Length > (directory ? 512 : 500)) throw new InvalidDataException();
        var result = new List<object>();
        using var sha = SHA256.Create();
        foreach (var row in rows.OfType<Fields>())
        {
            token.ThrowIfCancellationRequested();
            if (directory)
            {
                result.Add(new { type_id = Text(row, "type_id"), type_pid = Text(row, "type_pid"),
                    type_name = Label(Text(row, "type_name")) });
                continue;
            }
            string detail = Text(row, "vod_id", 129);
            if (!ValidId(detail) || id.Length > 0 && detail != id) continue;
            var title = TitleFields.ToDictionary(k => k, k => Label(Text(row, k)));
            title["vod_id"] = detail;
            title["vod_sub"] = Label(Text(row, "vod_sub", 512));
            title["vod_content"] = Label(Synopsis(row, title["vod_name"]));
            var poster = OnlineFeed.Link(site.Url, Text(row, "vod_pic", 4096));
            if (poster != null && VodCatalog.SafeAddress(poster) &&
                !poster.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) &&
                !poster.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                title["vod_pic"] = poster.AbsoluteUri;
                string hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(poster.AbsoluteUri)))
                    .Replace("-", "").ToLowerInvariant();
                Grant(source + "/pic/" + hash, poster);
            }
            if (id.Length == 0) Grant(source + "/id/" + detail, new Feed(site).Address(detail: detail));
            else
            {
                var groups = OnlineFeed.Parse(url, body, false, token, true)
                    .Where(e => e.IsEpisode && VodCatalog.SafeAddress(e.Url) && !e.Url.AbsoluteUri.Contains("$$$"))
                    .Take(500).GroupBy(e => Clean(e.Group)).ToArray();
                title["vod_play_from"] = string.Join("$$$", groups.Select(g => g.Key));
                title["vod_play_url"] = string.Join("$$$", groups.Select(g =>
                    string.Join("#", g.Select(e => Clean(e.Title) + "$" + e.Url.AbsoluteUri))));
            }
            result.Add(title);
            if (id.Length > 0) break;
        }
        var output = Encoding.UTF8.GetBytes(json.Serialize(new Fields { [key] = result, ["pagecount"] = Text(data, "pagecount") }));
        if (output.Length > Limit) throw new InvalidDataException();
        return output;
    }

    private static string Clean(string value) => VodCatalog.Label(value, "播放").Replace("$", "").Replace("#", "");
}
