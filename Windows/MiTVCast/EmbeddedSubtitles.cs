using System.Globalization;
using System.Text.RegularExpressions;

namespace MiTVCast;

// FFmpeg writes container metadata before opening outputs. Select by absolute stream
// index (not subtitle ordinal), independently of the order of attachments and audio.
internal static class EmbeddedSubtitles
{
    private static readonly Regex Stream = new(
        @"^  Stream #0:(\d{1,5})(?:\[.+?\])?(?:\(([^)]*)\))?: Subtitle: (\w+)", RegexOptions.CultureInvariant);
    private static readonly Regex Title = new(@"^\s+title\s*:\s*(.*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static int? Select(string info)
    {
        int? selected = null;
        int best = int.MaxValue;
        var lines = info.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.StartsWith("Stream mapping:", StringComparison.Ordinal) || line.StartsWith("Output #", StringComparison.Ordinal)) break;
            var match = Stream.Match(line);
            if (!match.Success) continue;
            var codec = match.Groups[3].Value;
            if (codec is not ("subrip" or "srt" or "ass" or "ssa" or "mov_text" or "webvtt" or "text")) continue;
            var title = "";
            for (int j = i + 1; j < lines.Length && lines[j].StartsWith("    ", StringComparison.Ordinal); j++)
            {
                var tag = Title.Match(lines[j]);
                if (tag.Success) { title = tag.Groups[1].Value.ToLowerInvariant(); break; }
            }
            var lang = match.Groups[2].Value.ToLowerInvariant().Replace('_', '-');
            bool simplified = lang is "chs" or "zh-cn" or "zh-hans" or "zh-sg" || title.Contains("简") ||
                title.Contains("簡") || title.Contains("simplified") || title.Contains("hans") || title.Contains("chs");
            bool traditional = lang is "cht" or "zh-tw" or "zh-hant" or "zh-hk" || title.Contains("繁") ||
                title.Contains("traditional") || title.Contains("hant") || title.Contains("cht");
            bool chinese = simplified || traditional || lang is "zh" or "chi" or "zho" or "cmn" ||
                title.Contains("中文") || title.Contains("chinese");
            int language = simplified ? 0 : chinese ? 1 : 2;
            int type = codec is "ass" or "ssa" ? 1 : 0;
            // A forced track often contains only signs or lyrics. Prefer full dialogue.
            bool partial = line.Contains("(forced)") || title.Contains("forced") || title.Contains("signs") ||
                title.Contains("仅标牌") || title.Contains("仅歌曲") || title.Contains("仅招牌");
            int score = language * 10 + (partial ? 30 : 0) +
                (language == 0 ? 2 * type + (line.Contains("(default)") ? 0 : 1) :
                    type + (line.Contains("(default)") ? 0 : 2));
            if (score >= best) continue;
            selected = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            best = score;
        }
        return selected;
    }

    internal static Task<SubtitleTrack?> LoadAsync(Uri source, CancellationToken token) =>
        CompatibilityVideo.ReadSubtitlesAsync(source, token);
}

// The WPF decoder does not expose subtitle streams. Keep the normalized SRT in
// memory only and look up text using the actual media clock, including after seeks.
internal sealed class SubtitleTrack
{
    private readonly (long start, long end, string text)[] cues;
    private static readonly Regex Tags = new(@"</?(?:[ibu]|font)(?:\s[^<>]*)?>|\{\\[^{}]*\}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Timing = new(
        @"^(\d{1,4}):([0-5]\d):([0-5]\d)[,.](\d{3})\s+-->\s+(\d{1,4}):([0-5]\d):([0-5]\d)[,.](\d{3})(?:\s|$)");
    private SubtitleTrack((long start, long end, string text)[] rows) => cues = rows;

    internal static SubtitleTrack? Parse(string srt)
    {
        if (srt.Length is 0 or > 4194304) return null;
        var rows = new List<(long start, long end, string text)>();
        using var input = new System.IO.StringReader(srt);
        while (rows.Count < 50000 && input.ReadLine() is { } line)
        {
            if (line.Length > 160) continue;
            Match t = Timing.Match(line.TrimStart('\uFEFF'));
            if (!t.Success) continue;
            long Value(int k) => long.Parse(t.Groups[k].Value, CultureInfo.InvariantCulture);
            long Millis(int k) => ((Value(k) * 60 + Value(k + 1)) * 60 + Value(k + 2)) * 1000 + Value(k + 3);
            long start = Millis(1), end = Millis(5);
            var parts = new List<string>();
            while (input.ReadLine() is { Length: > 0 } part)
            {
                if (parts.Count == 4 || part.Length > 1024) continue;
                var clean = System.Net.WebUtility.HtmlDecode(Tags.Replace(part, "")).Trim();
                if (clean.Length > 0) parts.Add(clean);
            }
            if (end > start && parts.Count > 0) rows.Add((start, end, string.Join("\n", parts)));
        }
        return rows.Count == 0 ? null : new SubtitleTrack(rows.OrderBy(x => x.start).ToArray());
    }

    internal string TextAt(TimeSpan position)
    {
        long now = position.Ticks / TimeSpan.TicksPerMillisecond;
        int low = 0, high = cues.Length;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (cues[middle].start <= now) low = middle + 1;
            else high = middle;
        }
        // Overlapping lines in ASS are common. Limit work per tick on malformed files.
        string text = "";
        for (int i = low - 1; i >= Math.Max(0, low - 32); i--)
        {
            if (cues[i].end <= now) continue;
            if (text.Length == 0) text = cues[i].text;
            else if (text != cues[i].text) return cues[i].text + "\n" + text;
        }
        return text;
    }
}
