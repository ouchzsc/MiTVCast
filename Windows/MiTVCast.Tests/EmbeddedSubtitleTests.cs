using System.IO;

namespace MiTVCast.Tests;

internal static class EmbeddedSubtitleTests
{
    internal static void Run(string root, Action<bool, string> check)
    {
        string prefix = "  Stream #0:0(kor): Video: h264\n  Stream #0:1(kor): Audio: eac3\n";
        string simplified = "  Stream #0:2(chi): Subtitle: ass (ssa) (default) (original)\r\n" +
            "      Metadata:\r\n        title           : Simplified\r\n";
        string srt = "  Stream #0:3(chi): Subtitle: subrip (srt) (original)\n      Metadata:\n        title : Simplified\n";
        string traditional = "  Stream #0:4(chi): Subtitle: ass (ssa) (dub)\n        title : Traditional\n" +
            "  Stream #0:5(chi): Subtitle: subrip (srt) (dub)\n        title : Traditional\n";
        string others = string.Concat(Enumerable.Range(6, 53).Select(i => $"  Stream #0:{i}(eng): Subtitle: subrip\n"));
        check(EmbeddedSubtitles.Select(prefix + simplified + srt + traditional + others) == 3 &&
            EmbeddedSubtitles.Select(prefix + simplified + traditional + others) == 2 &&
            EmbeddedSubtitles.Select(prefix + traditional + others) == 5,
            "57-track Matroska uses Simplified SRT, Simplified ASS, then other Chinese text");
        check(EmbeddedSubtitles.Select(srt.Replace("Simplified", "Simplified Signs & Songs") + simplified) == 2 &&
            EmbeddedSubtitles.Select(srt.Replace("(original)", "(forced)") + traditional) == 5,
            "Full dialogue takes priority over signs, lyrics and forced captions");
        check(EmbeddedSubtitles.Select(prefix + "  Stream #0:3[0x4](zho): Subtitle: mov_text\n" + others) == 3 &&
            EmbeddedSubtitles.Select(prefix + "  Stream #0:8(eng): Subtitle: subrip\n  Stream #0:9(jpn): Subtitle: ass (default)") == 9 &&
            EmbeddedSubtitles.Select(prefix + "  Stream #0:7(chi): Subtitle: hdmv_pgs_subtitle (default)") == null,
            "MOV stream IDs, default text and bitmap-only tracks are distinguished");
        var track = SubtitleTrack.Parse("1\r\n00:00:03,500 --> 00:00:05,100\r\n<i>你好</i>\r\n第二行\r\n\r\n" +
            "2\n00:00:01,000 --> 00:00:03,600\n{\\an8}开始 &amp; 测试\n\n" +
            "3\n00:00:05,100 --> 00:00:04,900\n乱序\n");
        string At(int ms) => track!.TextAt(TimeSpan.FromMilliseconds(ms));
        check(track != null && At(3500) == "开始 & 测试\n你好\n第二行" && At(3600) == "你好\n第二行" &&
            At(5100) == "" && At(1000) == "开始 & 测试" && At(999) == "" && SubtitleTrack.Parse("empty") == null,
            "Subtitle clock handles boundaries, overlap, style tags and backwards seeks");
        var temp = Path.GetFullPath(Path.Combine(root, "aliases-" + Guid.NewGuid().ToString("N")));
        var folder = Path.Combine(temp, "MiTVCast");
        Directory.CreateDirectory(folder);
        try
        {
            var first = Path.Combine(folder, "video.mkv");
            var next = Path.Combine(folder, "renamed.mkv");
            string Id(string file)
            {
                using var source = VideoServer.Open(file);
                return LibraryEntry.MediaId(source);
            }
            File.WriteAllBytes(first, new byte[] { 1 });
            var oldId = Id(first);
            File.Move(first, next);
            var newId = Id(next);
            var map = Path.Combine(folder, "resume-aliases.txt");
            File.WriteAllText(map, newId + " " + oldId + "\n");
            var aliases = ResumeAliases.Load(temp);
            File.AppendAllText(next, "changed");
            check(oldId != newId && aliases[newId] == oldId && !aliases.ContainsKey(Id(next)),
                "Mapped playback identity survives only the intended rename and not edited media");
            File.AppendAllText(map, oldId + " " + newId + "\n");
            check(ResumeAliases.Load(temp).Count == 0, "Ambiguous resume mappings do not override IDs");
            File.WriteAllText(map, "input.mp4 " + oldId);
            check(ResumeAliases.Load(temp).Count == 0, "Only local pairs of opaque resume hashes are accepted");
        }
        finally { Directory.Delete(temp, true); }
    }
}
