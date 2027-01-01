using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MiTVCast.Tests;

internal static class CatalogTests
{
    private static bool Denied(Action action)
    {
        try { action(); }
        catch (IOException) { return true; }
        return false;
    }

    private static void Cover(string video, int width)
    {
        var bitmap = BitmapSource.Create(width, 16, 96, 96, PixelFormats.Bgr24, null, new byte[width * 16 * 3], width * 3);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.ChangeExtension(video, ".png"));
        png.Save(output);
    }

    private static int Width(VideoLibrary library, string id)
    {
        using var stream = new MemoryStream(library.Thumbnail(id, default) ?? throw new Exception("Expected a real cover"));
        return new JpegBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0].PixelWidth;
    }

    internal static void Run(string folder, Action<bool, string> check)
    {
        var sandbox = Path.Combine(Path.GetFullPath(folder), "catalog-" + Guid.NewGuid().ToString("N"));
        string root = Path.Combine(sandbox, "share");
        string Put(string relative)
        {
            string path = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
            return path;
        }

        try
        {
            string lone = Put(@"single\旅行 (2024).mkv");
            Put(@"single\旅行 (2024).ToRrEnT");
            Put(@"single\旅行 (2024).srt");
            Put(@"single\.private.mp4");
            File.SetAttributes(Put(@"single\hidden.mp4"), FileAttributes.Hidden);
            Put("hidden.TORRENT");
            Put(@"empty\only.torrent");
            Directory.CreateDirectory(Path.Combine(root, "folder10"));
            Directory.CreateDirectory(Path.Combine(root, "folder2"));
            Put(@"single-episode\第一集.mov");
            Put(@"ad-title\广告故事 S01E01.mkv");
            Put(@"mixed\发布会 2025-01-26.mp4");
            Put(@"mixed\会议 1920x1080.mp4");
            Put(@"Captures\记录 (2025).mp4");
            Put(@"films\旧片（2008）.mkv");
            Put(@"films\新片 (2025).mp4");
            Put(@"films\样片.mp4");
            Put(@"film-clips\春 (2026).mp4");
            Put(@"film-clips\短片.mkv");
            Put(@"special\城 (2021).mkv");
            string trailer = Put(@"special\TrAiLeR\城 (2021) 预告片.mp4");
            Cover(trailer, 36);
            Put(@"multi\电影 (2025).mp4");
            Put(@"multi\花絮\片段.mp4");
            Put(@"multi\其他\片段.mp4");
            Put(@"deep\a\b\c\电影 (2016).mp4");
            Put(@"series\广告 EP01.mp4");
            Put(@"series\影片 (2022).mp4");
            Put(@"series\影集 EP10 (2026).mp4");
            Put(@"series\影集 第 02 集.mkv");
            Put(@"series\影集 第三话.mkv");
            Put(@"series\影集 S02E01.mp4");
            string first = Put(@"series\影集 S01E01.mp4");
            Cover(first, 32);
            Cover(Path.Combine(root, @"series\广告 EP01.mp4"), 48);
            for (int i = 1; i <= 6; i++) Put((i <= 2 ? @"split\" : @"split\other\") + $"漫游 S01E{i:D2}.mkv");
            foreach (string name in new[] { "漫游 S02E02", "漫游 S01E01", "他乡 S01E02", "电影 (2019)" })
            {
                Put(name + @"\漫游 S01E01.mp4");
                Put(name + @"\more\" + name + ".mp4");
            }

            var library = new VideoLibrary(root);
            var page = library.Page("", 0, default);
            LibraryItem Item(string name) => page.Items.Single(i => i.Name == name);
            check(page.Items.Where(i => i.Folder && i.Name.StartsWith("folder", StringComparison.Ordinal))
                .Select(i => i.Name).SequenceEqual(new[] { "folder2", "folder10" }),
                "Ordinary directories retain natural numeric order");
            var movie = Item("旅行 (2024).mkv");
            check(!movie.Folder && movie.Size == 3 && movie.Episodes == null && library.Video(movie.Id).Path == lone &&
                !library.IsCollection(movie.Id) && Denied(() => library.Page(movie.Id, 0, default)),
                "Promoted single movie keeps its real file identity despite subtitles and hidden files");
            check(!page.Items.Any(i => i.Name.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)) &&
                library.Page(Item("empty").Id, 0, default).Total == 0 && Item("empty").Episodes == null &&
                !library.IsCollection(Item("empty").Id) && Denied(() => library.Thumbnail(Item("empty").Id, default)),
                "Metadata files are absent from pages and cannot create a collection");
            check(Item("ad-title").Episodes == 1, "A series name starting with an ad-related word remains an episode");
            check(Item("single-episode").Episodes == 1 && Item("mixed").Episodes == 0 &&
                Item("Captures").Episodes == 0 && Item("multi").Episodes == 0 && Item("deep").Episodes == null,
                "An episode stays grouped, dates and resolutions do not count, and deeper folders stay accessible");
            check(new[] { "旧片（2008）.mkv", "新片 (2025).mp4", "样片.mp4", "春 (2026).mp4", "短片.mkv" }
                    .All(title => !Item(title).Folder && Path.GetFileName(library.Video(Item(title).Id).Path) == title),
                "Year-labelled movies and accompanying clips are all retained in the parent");
            var bonus = Item("城 (2021) · 附片");
            check(!Item("城 (2021).mkv").Folder && bonus.Folder && bonus.Episodes == 0 && Width(library, bonus.Id) == 36 &&
                library.Video(library.Page(bonus.Id, 0, default).Items.Single().Id).Path == trailer,
                "A trailer directory keeps its real cover and opens separately from the feature");

            var series = Item("series");
            var content = library.Page(series.Id, 0, default);
            check(series.Folder && series.Episodes == 5 && library.IsCollection(series.Id) && Denied(() => library.Video(series.Id)) &&
                Width(library, series.Id) == 32 && content.Total == 7 && content.Items.Take(5).Select(i => i.Name).SequenceEqual(
                    new[] { "影集 S01E01.mp4", "影集 第 02 集.mkv", "影集 第三话.mkv", "影集 EP10 (2026).mp4", "影集 S02E01.mp4" }),
                "Episode order and cover follow season and episode numbers even with a newer year on episode ten");
            var split = Item("split");
            var merged = library.Page(split.Id, 0, default);
            check(split.Episodes == 6 && merged.Items.Select(i => i.Name).SequenceEqual(
                Enumerable.Range(1, 6).Select(i => $"漫游 S01E{i:D2}.mkv")) &&
                library.Video(merged.Items.Last().Id).Path == Path.Combine(root, @"split\other\漫游 S01E06.mkv"),
                "Only unique episodes of one titled season are joined across one release subfolder");
            foreach (string name in new[] { "漫游 S02E02", "漫游 S01E01", "他乡 S01E02", "电影 (2019)" })
            {
                var separate = Item(name);
                check(separate.Episodes == 1 && library.Page(separate.Id, 0, default).Items.Any(i => i.Name == "more" && i.Folder),
                    "Keep unrelated or overlapping subfolder " + name);
            }

            string before = Path.Combine(sandbox, "before");
            Directory.Move(Path.GetDirectoryName(lone)!, before);
            Directory.CreateDirectory(Path.GetDirectoryName(lone)!);
            File.Move(Path.Combine(before, Path.GetFileName(lone)), lone);
            check(Denied(() => library.Video(movie.Id)), "A replacement parent invalidates a promoted movie");
            page = library.Page("", 0, default);
            check(Item("旅行 (2024).mkv").Id != movie.Id && Denied(() => library.Video(movie.Id)) &&
                Item("series").Id == series.Id, "Replacement changes the promoted ID and preserves unaffected folders");
            File.Move(first, Path.Combine(sandbox, "old.mp4"));
            Put(@"series\影集 S01E01.mp4");
            check(Denied(() => library.Thumbnail(series.Id, default)) &&
                !library.IsCollection("unknown") && Denied(() => library.Thumbnail("unknown", default)),
                "Collection art refuses a replaced episode and unissued IDs");
            try { library.Thumbnail(series.Id, new CancellationToken(true)); throw new Exception("Thumbnail ignored cancellation"); }
            catch (OperationCanceledException) { check(true, "Collection thumbnails honor cancellation"); }

            root = Path.Combine(sandbox, "pages");
            var sameYear = Enumerable.Range(1, 30).Select(i => $"clip{i} (2022).mp4").ToArray();
            foreach (var name in sameYear.Reverse()) Put(name);
            Put("a (1999).mp4");
            Put("0.mp4");
            Cover(Put(@"set\movie (2008).mp4"), 32);
            string newest = Put(@"set\movie（2025）.mp4");
            Cover(Put(@"other\movie (2008).mp4"), 48);
            var paged = new VideoLibrary(root);
            var one = paged.Page("", 0, default);
            var two = paged.Page("", 32, default);
            check(one.Total == 35 && one.Items.Count == 32 && two.Total == 35 && two.Items.Count == 3 &&
                paged.Video(one.Items[0].Id).Path == newest && one.Items.Skip(1).Take(30).Select(i => i.Name).SequenceEqual(sameYear) &&
                two.Items.Skip(1).Select(i => i.Name).SequenceEqual(new[] { "a (1999).mp4", "0.mp4" }),
                "Promoted and loose films sort together before paging, newest year first, natural ties and undated last");
            var twins = new[] { one.Items.Last(), two.Items.First() };
            check(twins.All(i => i.Name == "movie (2008).mp4") && twins.Select(i => paged.Video(i.Id).Path).Distinct().Count() == 2 &&
                twins.Select(i => Width(paged, i.Id)).OrderBy(n => n).SequenceEqual(new[] { 32, 48 }),
                "Identical movie names across the page boundary retain distinct file identities and covers");
            var ids = one.Items.Concat(two.Items).Select(i => i.Id).ToArray();
            check(ids.Distinct().Count() == 35 && ids.SequenceEqual(paged.Page("", 0, default).Items
                .Concat(paged.Page("", 32, default).Items).Select(i => i.Id)),
                "Year sorting preserves the same ordered IDs across repeated reads of both pages");

            if (CreateHardLinkW(Path.Combine(root, "linked.mp4"), first, IntPtr.Zero))
                check(paged.Page("", 0, default).Total == 35, "Do not expand a hard-linked media alias");

            check(LibraryEntry.FilmYear("1917 (2019)") == 2019 && LibraryEntry.FilmYear("电影 (2025) 1920x1080") == 2025 &&
                LibraryEntry.FilmYear("2001 太空漫游") == 0 && LibraryEntry.FilmYear("Film.2025.1080p") == 2025 &&
                LibraryEntry.FilmYear("影片【2004】") == 2004 && LibraryEntry.FilmYear("Film [2020]") == 2020,
                "prefer explicit years over numbers in movie titles and technical tags");
            check(new[] { "1917", "录像 1920×1080", "录像 1920 x 1080", "录像 1080 x 1920", "录像 2160p",
                "片段 2026-01-30 20-30", "片段 2026.01.30", "片段 30-01-2026", "片段 20260130", "片段 2026年1月30日" }
                .All(title => LibraryEntry.FilmYear(title) == 0), "dimensions, dates and numeric titles are not film years");

            root = Path.Combine(sandbox, "mixed-years");
            Put(@"甲片 (2023)\正片.mp4");
            Put(@"乙片 (2026)\1917 (2019).mp4");
            Put(@"影集 (2027)\影集 S01E01.mkv");
            Put(@"Captures\A (2019).mp4");
            Put(@"Captures\B (2025).mp4");
            Put("2001 太空漫游.mkv");
            Put("电影 (2025) 1920x1080.mkv");
            Put("电影 (2026) 预告片.mkv");
            var films = new VideoLibrary(root);
            var rows = films.Page("", 0, default).Items;
            check(rows.Take(4).Select(item => item.Name).SequenceEqual(new[] {
                    "影集 (2027)", "电影 (2025) 1920x1080.mkv", "正片.mp4", "1917 (2019).mp4" }) &&
                rows[0].Episodes == 1 && rows[4].Name == "Captures" && rows[5].Name == "2001 太空漫游.mkv" &&
                rows[6].Name == "电影 (2026) 预告片.mkv",
                "file year wins over the single movie folder, dated seasons and films precede recordings, unknown years and trailers");
            var recordings = films.Page(rows.Single(item => item.Name == "Captures").Id, 0, default);
            check(recordings.Items[0].Name == "A (2019).mp4", "screen recordings keep their original natural order");
        }
        finally
        {
            if (Directory.Exists(sandbox)) Directory.Delete(sandbox, true);
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLinkW(string name, string existing, IntPtr security);
}
