using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace MiTVCast;

internal sealed class CinemaVariant
{
    public string SourceId { get; set; } = "";
    public string DetailId { get; set; } = "";
    [ScriptIgnore] public string Name { get; set; } = "";
    [ScriptIgnore] public Uri Url { get; set; } = null!;
}

internal sealed class CinemaTitle
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Section { get; set; } = "";
    public string Genre { get; set; } = "";
    public string Area { get; set; } = "";
    public string Remarks { get; set; } = "";
    public string Director { get; set; } = "";
    public string Actors { get; set; } = "";
    public string Overview { get; set; } = "";
    public int? Year { get; set; }
    public double? Rating { get; set; }
    [ScriptIgnore] public Uri? Poster { get; set; }
    public List<CinemaVariant> Variants { get; set; } = new();
    internal string Updated = "", Language = "";
    internal long? Douban;

    internal static string Normalized(string text) =>
        new(text.Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c) &&
            !char.IsPunctuation(c)).Select(char.ToLowerInvariant).ToArray());

    internal string LookupName
    {
        get
        {
            if (Year.HasValue)
                foreach (string suffix in new[] { $"({Year})", $"（{Year}）", $"{Year}" })
                    if (Title.Length > suffix.Length && Title.EndsWith(suffix, StringComparison.Ordinal))
                        return Title.Substring(0, Title.Length - suffix.Length).Trim();
            return Title;
        }
    }

    // Different seasons and language editions can share a Douban identifier.
    private static readonly Regex Edition = new(
        @"(第[一二三四五六七八九十百0-9]+[季部]|(?<![0-9])[0-9]{1,2})?(粤语|国语|普通话|原声|日语|英语|韩语|台配|中配)?版?$");
    private string NameKey => Year == null ? "" : $"name:{Section}:{Year}:{Normalized(LookupName)}";
    private string ExactKey
    {
        get
        {
            if (Douban == null) return "";
            var parts = Edition.Match(Normalized(LookupName));
            return $"db:{Douban}:{parts.Groups[1].Value}:{parts.Groups[2].Value}";
        }
    }

    internal bool Matches(CinemaTitle other)
    {
        if (Language.Length > 0 && other.Language.Length > 0 && Language != other.Language) return false;
        if (Douban.HasValue && other.Douban.HasValue) return ExactKey == other.ExactKey;
        return Year.HasValue && NameKey == other.NameKey ||
            Variants.Any(a => other.Variants.Any(b => a.SourceId == b.SourceId && a.DetailId == b.DetailId));
    }

    internal void Merge(CinemaTitle other)
    {
        foreach (var variant in other.Variants)
            if (!Variants.Any(v => v.SourceId == variant.SourceId && v.DetailId == variant.DetailId))
                Variants.Add(variant);
        Poster ??= other.Poster;
        Rating ??= other.Rating;
        Year ??= other.Year;
        Douban ??= other.Douban;
        if (Language.Length == 0) Language = other.Language;
        if (Area.Length == 0) Area = other.Area;
        if (Director.Length == 0) Director = other.Director;
        if (Actors.Length == 0) Actors = other.Actors;
        if (Overview.Length < other.Overview.Length) Overview = other.Overview;
        bool newer = string.CompareOrdinal(Updated, other.Updated) < 0;
        if (Remarks.Length == 0 || newer && other.Remarks.Length > 0) Remarks = other.Remarks;
        if (newer) Updated = other.Updated;
    }

    internal static List<CinemaTitle> Merged(IEnumerable<CinemaTitle> titles, bool recent)
    {
        var result = new List<CinemaTitle>();
        var index = new Dictionary<string, List<CinemaTitle>>();
        foreach (var item in titles)
        {
            var keys = new[] { item.ExactKey, item.NameKey, item.Id };
            CinemaTitle? found = null;
            foreach (var key in keys)
                if (key.Length > 0 && index.TryGetValue(key, out var options) &&
                    (found = options.FirstOrDefault(t => t.Matches(item))) != null) break;
            if (found != null) found.Merge(item);
            else
            {
                found = (CinemaTitle)item.MemberwiseClone();
                found.Variants = item.Variants.ToList();
                result.Add(found);
            }
            foreach (var key in keys.Where(k => k.Length > 0))
            {
                if (!index.TryGetValue(key, out var group)) index[key] = group = new();
                if (!group.Contains(found)) group.Add(found);
            }
        }
        return result.OrderByDescending(t => recent ? 0 : t.Year ?? 0)
            .ThenByDescending(t => t.Updated, StringComparer.Ordinal)
            .ThenBy(t => t.Title).ThenBy(t => t.Id, StringComparer.Ordinal).ToList();
    }
}
