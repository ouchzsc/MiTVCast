using System.IO;

namespace MiTVCast.Tests;

internal static class YearOrderTests
{
    internal static void Run(string folder, Action<bool, string> check)
    {
        string root = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(folder),
            "year-order-" + Guid.NewGuid().ToString("N"))).FullName;
        void Put(string relative)
        {
            string path = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[] { 1 });
        }
        try
        {
            Put(@"远行 第二季（2026）\远行 S02E01 - 归途.mkv");
            Put("Movie.2025.1080p.mp4");
            Put(@"旧城 (2024)\旧城 第11集.mkv");
            Put(@"旧城 (2024)\旧城 第2集.mkv");
            Put(@"旧城 (2024)\旧城 第12集 (2028).mkv");
            Put(@"旧城 (2024)\字幕包\字幕.srt");
            Put(@"终点完结篇（2023）\终点 最终季 Part 3 SP2.mkv");
            Put(@"终点完结篇（2023）\终点 最终季 Part 3.mkv");
            Put(@"终点 最终季 Part 2（2022）\终点 最终季 Part 2 第76集.mp4");
            Put(@"终点 最终季 Part 1（2020）\终点 最终季 Part 1 NCOP.mkv");
            Put(@"终点 最终季 Part 1（2020）\终点 最终季 Part 1 NCED.mkv");
            Put(@"终点 最终季 Part 1（2020）\终点 最终季 Part 1 第01集.mkv");
            Put(@"风声 (2008)\风声 (2008).mkv");
            Put(@"风声 (2008)\风声 (2008) 样片.mkv");
            Put(@"风声 (2008)\他片 (2029) 预告片.mkv");
            Put(@"雨 (2005)\雨 (2005).mp4");
            Put(@"雨 (2005)\附片\样片.mp4");
            Put("小路 (2000).mkv");
            Put(@"未定\未定 S01E02 (2029).mkv");
            Put("1917.mp4");

            var library = new VideoLibrary(root);
            var items = library.Page("", 0, default).Items;
            check(items.Select(i => i.Name).SequenceEqual(new[] {
                "远行 第二季（2026）", "Movie.2025.1080p.mp4", "旧城 (2024)", "终点完结篇（2023）",
                "终点 最终季 Part 2（2022）", "终点 最终季 Part 1（2020）", "风声 (2008).mkv",
                "风声 (2008) 样片.mkv", "雨 (2005).mp4", "雨 (2005) · 附片",
                "小路 (2000).mkv", "未定", "1917.mp4", "他片 (2029) 预告片.mkv" }),
                "dated seasons, finales, promoted samples and dotted film names share one newest-first order");
            check(items[0].Episodes == 1 && items[2].Episodes == 3 && items[3].Episodes == 0 &&
                items[4].Episodes == 1 && items[5].Episodes == 1 && items[11].Episodes == 1,
                "dating collections leaves episode counts and unnumbered specials intact");
            check(library.Page(items[2].Id, 0, default).Items.Where(i => !i.Folder).Select(i => i.Name)
                .SequenceEqual(new[] { "旧城 第2集.mkv", "旧城 第11集.mkv", "旧城 第12集 (2028).mkv" }) &&
                library.Page(items[5].Id, 0, default).Items.First().Name.EndsWith("第01集.mkv", StringComparison.Ordinal),
                "episode number beats dates and opening or ending extras inside a season");

            // Insert enough newer films to push the dated finale just over the page boundary.
            for (int i = 1; i <= VideoLibrary.PageSize - 3; i++) Put($"Film{i} (2027).mp4");
            var first = library.Page("", 0, default);
            var second = library.Page("", VideoLibrary.PageSize, default);
            check(first.Items.Last().Id == items[2].Id && second.Items.First().Id == items[3].Id &&
                first.Items.Concat(second.Items).Skip(VideoLibrary.PageSize - 3).Select(i => i.Id)
                    .SequenceEqual(items.Select(i => i.Id)),
                "dated collections keep their order and IDs across page boundaries");
            foreach (var page in new[] { first, second })
            {
                var remote = DesktopLibraryWire.ReadPage(DesktopLibraryWire.Page(page), "", page.Offset);
                check(remote.Items.Select(i => (i.Id, i.Name, i.Episodes)).SequenceEqual(
                    page.Items.Select(i => (i.Id, i.Name, i.Episodes))),
                    "peer page preserves mixed year order, IDs and episode counts at offset " + page.Offset);
            }
        }
        finally { Directory.Delete(root, true); }
    }
}
