using System.Globalization;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace MiTVCast;

// Website destinations are deliberately separate from playable or castable OnlineEntry objects.
internal sealed class LiveShow
{
    public string Title { get; }
    public string Detail { get; }
    internal bool IsGame { get; }
    internal Uri Url { get; }
    internal long Start { get; }
    internal long End { get; }

    internal LiveShow(string title, string detail, Uri url, long start, long end, bool isGame)
    {
        Title = title;
        Detail = detail;
        Url = url;
        Start = start;
        End = end;
        IsGame = isGame;
    }

    internal bool Current(long now) => Start <= now && now < End;
}

internal static class LiveGuide
{
    private static readonly (string Id, string Title, Uri Url)[] Channels = ReadChannels();
    internal static readonly Uri ProgramsUrl = new("https://api.cntv.cn/epg/nowepg?c=" +
        string.Join(",", Channels.Select(c => c.Id)) + "&serviceId=tvcctv");
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    private static readonly Regex League = new("美国职业篮球联赛|美国男篮职业联赛|美国男子职业篮球联赛|美职篮|(?<![a-z])NBA(?![a-z])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Excluded = new("录像|录播|回放|重播|集锦|精华|五佳|十佳|回顾|经典|前瞻|预告|赛前|赛后|新闻|快讯|专访|精选");

    internal static Uri[] ScheduleUrls(DateTimeOffset now) => new[] { 0, 1 }.Select(day =>
        new Uri("https://api.cntv.cn/epg/getEpgInfoByChannelNew?c=cctv5,cctv5plus,cctv16&serviceId=tvcctv&d=" +
            now.ToOffset(Beijing).AddDays(day).ToString("yyyyMMdd", CultureInfo.InvariantCulture))).ToArray();

    private static (string, string, Uri)[] ReadChannels()
    {
        using var stream = typeof(LiveGuide).Assembly.GetManifestResourceStream("MiTVCast.Live.json")
            ?? throw new InvalidDataException();
        using var contents = new MemoryStream();
        stream.CopyTo(contents);
        return Decode(contents.ToArray(), "array").Elements("item")
            .Where(row => Name(row, "group") == "CCTV")
            .Select(row => (id: Name(row, "id"), title: Name(row, "title"), url: Field(row, "url", "string")))
            .Where(c => Regex.IsMatch(c.id, @"\Acctv(?:[1-8]|1[0-35-7]|5plus|child|jilu)\z") &&
                c.title.Length > 0 && c.url == "https://tv.cctv.com/live/" + c.id + "/")
            .GroupBy(c => c.id).Select(g => g.First()).Select(c => (c.id, c.title, new Uri(c.url))).ToArray();
    }

    private static long Number(XElement row, string key) =>
        long.TryParse(Field(row, key, "number"), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : -1;

    // The Framework JSON reader preserves field types and duplicate keys.
    private static XElement Decode(byte[] bytes, string type)
    {
        if (bytes.Length > 1024 * 1024) throw new InvalidDataException();
        using var reader = JsonReaderWriterFactory.CreateJsonReader(bytes, new XmlDictionaryReaderQuotas { MaxDepth = 16 });
        var root = XElement.Load(reader);
        return (string?)root.Attribute("type") == type ? root : throw new InvalidDataException();
    }

    private static string Field(XElement row, string field, string type)
    {
        var item = row.Elements(field).SingleOrDefault();
        return item != null && (string?)item.Attribute("type") == type ? item.Value : "";
    }

    private static string Name(XElement row, string field)
    {
        var name = Field(row, field, "string");
        return name.Length <= 120 && !name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format)
            ? VodSite.Label(name, "") : "";
    }

    private static bool Sports(string channel) => channel is "cctv5" or "cctv5plus" or "cctv16";

    private static bool Game(string title) => League.IsMatch(title) && !Excluded.IsMatch(title);

    private static string Matchup(string title) =>
        Regex.Replace(title, @"^.*?[(（]([^()（）-]+)-([^()（）-]+)[)）].*$", "$1  vs  $2");

    internal static LiveShow[] Programs(byte[] bytes, long now)
    {
        var current = Decode(bytes, "array").Elements("item")
            .Select(row => (row, start: Number(row, "ints"), end: Number(row, "inte")))
            .Where(p => p.start > 0 && p.start <= now && now < p.end && p.end - p.start <= 86400)
            .ToLookup(p => Name(p.row, "c"));
        var shows = new List<LiveShow>();
        foreach (var channel in Channels)
        {
            // A missing, ambiguous or non-numeric access flag must never enable a link.
            if (current[channel.Id].Count() != 1) continue;
            var (row, start, end) = current[channel.Id].First();
            if (Field(row, "vip_flag", "number") != "0") continue;
            var detail = Name(row, "t");
            if (detail.Length == 0) continue;
            var game = Sports(channel.Id) && Game(detail);
            shows.Add(new LiveShow(channel.Title, game ? Matchup(detail) : detail, channel.Url, start, end, game));
        }
        return shows.ToArray();
    }

    // The schedule is informational. Its player URLs and access flags cannot enable playback.
    internal static (long Start, string Channel, string Title)[] Schedule(byte[] bytes)
    {
        var data = Decode(bytes, "object").Element("data") ?? throw new InvalidDataException();
        var slots = new List<(long, string, string)>();
        foreach (var channel in Channels.Where(c => Sports(c.Id)))
        {
            foreach (var row in data.Elements(channel.Id).Elements("list").Elements("item"))
            {
                var name = Name(row, "title");
                var start = Number(row, "startTime");
                if (start > 0 && Number(row, "endTime") > start && Game(name)) slots.Add((start, channel.Title, name));
            }
        }
        return slots.ToArray();
    }

    internal static string[] Previews(IEnumerable<(long Start, string Channel, string Title)> slots, DateTimeOffset now)
    {
        var today = new DateTimeOffset(now.ToOffset(Beijing).Date, Beijing);
        // A single game may be split into two broadcasts by the noon news.
        return slots.Where(s => s.Start >= today.ToUnixTimeSeconds() && s.Start < today.AddDays(2).ToUnixTimeSeconds())
            .OrderBy(s => s.Start)
            .Select(s => (time: DateTimeOffset.FromUnixTimeSeconds(s.Start).ToOffset(Beijing), s.Channel, s.Title))
            .GroupBy(s => (s.time.Date, s.Title)).Select(group => group.First())
            .Where(s => s.time > now).Take(4)
            .Select(s => s.time.ToString("MM/dd HH:mm", CultureInfo.InvariantCulture) + "    " + s.Channel + "    " + Matchup(s.Title)).ToArray();
    }
}
