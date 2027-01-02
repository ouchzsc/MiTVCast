using System.Text;

namespace MiTVCast.Tests;

internal static class LiveGuideTests
{
    internal static void Run(Action<bool, string> check)
    {
        byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
        string Row(string channel, string title, string flag = "0") =>
            $"{{\"c\":\"{channel}\",\"t\":\"{title}\",\"vip_flag\":{flag},\"ints\":100,\"inte\":200," +
            "\"burl\":\"https://other.invalid/\"}";
        LiveShow[] Read(params string[] rows) => LiveGuide.Programs(Bytes("[" + string.Join(",", rows) + "]"), 100);

        var free = Read(Row("cctv5", "NBA 常规赛"), Row("cctv5plus", "体育", "1"), Row("cctv2", "财经", "null"),
            Row("cctv3", "综艺", "\"0\""), Row("unknown", "其他"), Row("cctv1", "综合", "false"),
            Row("cctv4", "中文国际").Replace("\"vip_flag\":0,", ""), Row("cctv8", "电视剧").Replace("200", "100"),
            Row("cctv9", "纪录"), Row("cctv10", "科教").Replace("100", "101"), Row("cctv11", "https://other.invalid/"),
            Row("cctv12", "社会\\n与法"), Row("cctv13", new string('a', 121)), Row("cctvchild", "少儿"));
        check(free.Length == 2 && free[0].Url.AbsoluteUri == "https://tv.cctv.com/live/cctv5/" && free[0].IsGame &&
            free[1].Url.AbsoluteUri == "https://tv.cctv.com/live/cctvchild/" && !free[1].IsGame,
            "only current channels with numeric zero use the embedded official pages, never feed URLs");
        check(!free[0].Current(99) && free[0].Current(100) && !free[0].Current(200), "recheck programme boundaries at launch");
        check(Read(Row("cctv5", "体育"), Row("cctv5", "体育", "1")).Length == 0, "ambiguous programme records fail closed");
        bool rejected = false;
        try { Read(Row("cctv5", "体育", "1,\"vip_flag\":0")); }
        catch (InvalidOperationException) { rejected = true; }
        check(rejected, "duplicate access fields cannot turn a paid programme into a free one");
        var games = Read(Row("cctv5plus", "美国职业篮球联赛"), Row("cctv16", "美国男篮职业联赛"), Row("cctv1", "NBA"));
        check(games.Count(g => g.IsGame) == 2, "only sports channels can provide NBA games");
        check(Read(Row("cctv5", "美国职业篮球联赛-常规赛(独行侠-火箭)")).Single().Detail == "独行侠  vs  火箭",
            "keep the team names visible on narrow screens");
        foreach (var title in new[] { "实况录像-美职篮", "NBA集锦", "NBA前瞻", "NBA回放", "WNBA", "美职篮赛后专访" })
            check(!Read(Row("cctv5", title)).Single().IsGame, "not a live NBA game: " + title);

        var now = DateTimeOffset.FromUnixTimeSeconds(1798819200);
        var urls = LiveGuide.ScheduleUrls(now);
        check(urls[0].Query.EndsWith("20270102") && urls[1].Query.EndsWith("20270103"),
            "both schedule dates follow Beijing midnight");
        var slots = LiveGuide.Schedule(Bytes("{\"data\":{\"cctv5\":{\"list\":[" +
            "{\"startTime\":1798949700,\"endTime\":1798954500,\"title\":\"美职篮常规赛\"}," +
            "{\"startTime\":1798945200,\"endTime\":1798948800,\"title\":\"美职篮常规赛\"}," +
            "{\"startTime\":1798948800,\"endTime\":1798949700,\"title\":\"NBA回放\"}," +
            "{\"startTime\":1798852800,\"endTime\":1798858800,\"title\":\"nba 季后赛\"}]}}}"));
        var previews = LiveGuide.Previews(slots, now);
        check(previews.Length == 2 && previews[0].StartsWith("01/02 09:20") && previews[1].StartsWith("01/03 11:00") &&
            LiveGuide.Previews(slots, DateTimeOffset.FromUnixTimeSeconds(1798948800)).Length == 0,
            "merge split games before filtering started games and format previews in Beijing time");
        check(LiveGuide.Previews(Enumerable.Range(1, 8).Select(n => (1798852800L + n, "体育", "美职篮" + n)), now).Length == 4,
            "bound the number of announcements");
    }
}
