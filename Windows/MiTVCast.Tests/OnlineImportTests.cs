using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MiTVCast.Tests;

internal static class OnlineImportTests
{
    internal static void Run(string folder, Action<bool, string> check)
    {
        static bool Rejected(Action action)
        {
            try { action(); return false; }
            catch (InvalidDataException e) { return !e.Message.Contains("private"); }
        }

        const string list = "#EXTM3U\r\n#EXTINF:-1 group-title=\"城市, 自然\",山河\r\n" +
            "https://tv.invalid/live.M3U8?key=private\r\n#EXTINF:-1 tvg-name='短片',\n#EXTGRP:人文\n" +
            "http://tv.invalid/film.mp4\nhttps://tv.invalid/live/1\n";
        const string bad = "local.mp4\n//tv.invalid/stream.m3u8\nfile:///C:/movie.mp4\nhttp://127.0.0.1/x.mp4\n" +
            "http://10.0.0.1/s.m3u8\nhttps://tv.local/a.mp4\nhttps://name:private@tv.invalid/live.m3u8\n" +
            "javascript:void(0)\nhttps://tv.invalid/list.m3u\nhttps://tv.invalid/site.json\nhttps://tv.invalid/plugin.js\n";
        var live = OnlineFeed.Imported("\uFEFF" + list + bad, true, default);
        check(OnlineFeed.Imported("#EXTM3U\nhttps://tv.invalid/channel.ts", true, default).Count == 1,
            "direct live MPEG-TS remains supported for imported lists");
        var vod = OnlineFeed.Imported(list + bad, false, default);
        check(live.Count == 3 && live[0].Title == "山河" && live[0].Group == "城市, 自然" &&
            live[0].Url.Query == "?key=private" && live[1].Title == "短片" && live[1].Group == "人文" &&
            live[2].Url.AbsolutePath == "/live/1" && vod.Count == 2 && vod.All(x => !x.IsFolder && !x.IsSite),
            "local lists preserve channel metadata and reject relative, local, executable and nested sources");
        check(OnlineFeed.Imported("https://tv.invalid/film.mp4?key=private", false, default).Single().Title == "film.mp4",
            "fallback titles never display URL queries");
        check(new[] { bad, "", "{\"sites\":[]}", "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=10\nhttps://tv.invalid/a.m3u8",
            "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\nhttps://tv.invalid/seg.mp4\n#EXT-X-ENDLIST" }
            .All(text => Rejected(() => OnlineSubscription.Import("列表", text, true))),
            "invalid imports, HLS variants and segments fail without disclosing addresses");
        check(Rejected(() => OnlineSubscription.Import(" ", list, true)) &&
            Rejected(() => OnlineSubscription.Import("列表", list + new string('中', 1500000), false)) &&
            Rejected(() => OnlineFeed.Imported(string.Concat(Enumerable.Repeat("https://tv.invalid/a.mp4\n", 10001)), true, default)),
            "snapshot names, encoded bytes and number of entries are bounded");
        bool cancelled = false;
        try { OnlineFeed.Imported(list, true, new CancellationToken(true)); }
        catch (OperationCanceledException) { cancelled = true; }
        check(cancelled, "a cancelled snapshot parse produces no entries");

        var dir = Directory.CreateDirectory(Path.Combine(folder, "import-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string file = Path.Combine(dir, "private.M3U8");
            File.WriteAllText(file, list, Encoding.UTF8);
            var source = OnlineSubscription.Import("我的频道", OnlineSubscriptions.ReadPlaylist(file), true);
            check(source.Playlist == list && source.Url.Scheme == "mitvcast-m3u" &&
                source.Url != OnlineSubscription.Import(source.Name, list, true).Url &&
                OnlineFeed.ValidUrl(source.Url.AbsoluteUri) == null && File.ReadAllText(file) == list,
                "read UTF-8 BOM without changing the source and use unique non-network IDs");
            File.Delete(file);
            string invalid = Path.Combine(dir, "private.m3u");
            File.WriteAllBytes(invalid, new byte[] { 0xc3, 0x28 });
            string wrong = Path.Combine(dir, "private.txt");
            File.WriteAllText(wrong, list);
            check(new[] { invalid, wrong, Path.Combine(dir, "NUL.m3u"), "private.m3u", "https://tv.invalid/private.m3u",
                @"\\tv.invalid\private.m3u", @"\\.\pipe\private.m3u", wrong + ":private.m3u" }
                .All(path => Rejected(() => OnlineSubscriptions.ReadPlaylist(path))),
                "bad UTF-8, other file types, relative paths, URLs, UNC, devices and alternate streams fail privately");
            using (var stream = File.Create(invalid)) stream.SetLength(OnlineFeed.MaxBytes + 1);
            check(Rejected(() => OnlineSubscriptions.ReadPlaylist(invalid)), "reject oversized files before reading");
            File.Delete(invalid);
            File.Delete(wrong);

            string saved = Path.Combine(dir, "online-live.bin");
            const string url = "https://tv.invalid/list.m3u?key=private";
            var store = new OnlineSubscriptions(dir, true);
            using var data = new MemoryStream();
            using (var writer = new BinaryWriter(data, Encoding.UTF8, true))
            {
                writer.Write(1);
                writer.Write("旧订阅");
                writer.Write(url);
            }
            byte[] legacy = ProtectedData.Protect(data.ToArray(), Encoding.ASCII.GetBytes("MiTVCast/1/online-live.bin"),
                DataProtectionScope.CurrentUser);
            File.WriteAllBytes(saved, legacy);
            var original = store.Read().Single();
            check(original.Url.AbsoluteUri == url && original.Playlist == null && legacy.SequenceEqual(File.ReadAllBytes(saved)),
                "legacy URL subscriptions open without rewriting their protected file");
            store.Save(new[] { original, source });
            var restored = store.Read();
            check(restored.Count == 2 && restored[0].Url == original.Url && restored[1].Url == source.Url &&
                restored[1].Name == source.Name && restored[1].Playlist == list && Directory.GetFiles(dir).Length == 1 &&
                !Encoding.UTF8.GetString(File.ReadAllBytes(saved)).Contains("private") &&
                new OnlineSubscriptions(dir, false).Read().Count == 0,
                "snapshots survive removal of the input file and share per-shelf, per-user protection with URL lists");
            check(Rejected(() => store.Save(new[] { source, source })) && store.Read().Count == 2,
                "a failed save preserves the previous list");
            string padded = list + "#" + new string('中', 100000);
            var large = Enumerable.Range(0, 60).Select(_ => new OnlineSubscription("频道", Guid.NewGuid(), padded)).ToArray();
            check(Rejected(() => store.Save(large)) && store.Read().Count == 2,
                "an oversized aggregate of otherwise valid snapshots cannot overwrite the previous store");
            store.Save(new[] { original });
            check(store.Read().Single().Playlist == null && Directory.GetFiles(dir).Length == 1,
                "removing the last snapshot preserves the URL without leaving extra files");
        }
        finally { Directory.Delete(dir, true); }
    }
}
