using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace MiTVCast;

// Persist a small allow-list of fields only. Rebuild detail links from subscriptions
// that are still present and enabled, never from a saved URL or a provider label.
internal sealed class CinemaCollection
{
    internal sealed class Key
    {
        public string Source { get; set; } = "";
        public string Detail { get; set; } = "";
        internal bool Matches(CinemaVariant variant) => Source == variant.SourceId && Detail == variant.DetailId;
    }

    internal sealed class Record
    {
        public string Title { get; set; } = "";
        public string Section { get; set; } = "";
        public int? Year { get; set; }
        public List<Key> Keys { get; set; } = new();
        public string Episode { get; set; } = "";
        public int Elapsed { get; set; }
        public int Duration { get; set; }

        internal bool Matches(CinemaTitle title) => Keys.Any(key => title.Variants.Any(key.Matches));
        internal int Resume(CinemaVariant variant, OnlineEntry entry) =>
            Keys.Count > 0 && Keys[0].Matches(variant) && Episode == entry.Title ? Elapsed : 0;
    }

    private sealed class Saved
    {
        public List<string> Disabled { get; set; } = new();
        public List<Record> Favorites { get; set; } = new();
        public List<Record> History { get; set; } = new();
    }

    private readonly string path;
    private readonly Saved data;
    private readonly Dictionary<string, OnlineSubscription> sources;
    private static readonly byte[] Entropy = Encoding.ASCII.GetBytes("MiTVCast/Cinema/1");
    private const int MaxSize = 4 << 20;
    internal bool Failed { get; private set; }

    internal CinemaCollection(string directory, IEnumerable<OnlineSubscription> subscriptions)
    {
        path = Path.Combine(directory, "cinema.bin");
        sources = subscriptions.ToDictionary(CinemaCatalog.SourceId);
        data = new Saved();
        if (!File.Exists(path)) return;
        try
        {
            Guard(directory);
            Guard(path);
            if (new FileInfo(path).Length > MaxSize) throw new InvalidDataException();
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
            var records = new JavaScriptSerializer { MaxJsonLength = MaxSize }.Deserialize<Saved>(Encoding.UTF8.GetString(bytes));
            bool changed = records.Disabled.RemoveAll(id => !sources.ContainsKey(id)) > 0;
            foreach (var list in new[] { records.Favorites, records.History })
            {
                foreach (var item in list)
                {
                    // The first key identifies the version that was actually watched.
                    if (item.Elapsed > 0 && item.Keys.Count > 0 && !sources.ContainsKey(item.Keys[0].Source))
                        item.Keys.Clear();
                    changed |= item.Keys.RemoveAll(key => !sources.ContainsKey(key.Source)) > 0;
                }
                changed |= list.RemoveAll(record => record.Keys.Count == 0) > 0;
            }
            data = records;
            if (changed) Save();
        }
        catch (Exception ex) when (OnlineSubscriptions.IsStorageError(ex) || ex is InvalidOperationException)
        {
            Failed = true;
        }
    }

    internal bool Enabled(OnlineSubscription source) => !data.Disabled.Contains(CinemaCatalog.SourceId(source));

    internal void Toggle(OnlineSubscription source)
    {
        string id = CinemaCatalog.SourceId(source);
        if (!data.Disabled.Remove(id)) data.Disabled.Add(id);
        Save();
    }

    internal IEnumerable<CinemaTitle> Titles(bool history)
    {
        foreach (var record in history ? data.History : data.Favorites)
        {
            var item = new CinemaTitle { Title = record.Title, Section = record.Section, Year = record.Year };
            foreach (var key in record.Keys)
            {
                if (data.Disabled.Contains(key.Source) || !sources.TryGetValue(key.Source, out var source) ||
                    OnlineFeed.SiteDetail(source.Url, key.Detail) is not { } url) continue;
                item.Variants.Add(new CinemaVariant
                {
                    SourceId = key.Source, DetailId = key.Detail, Name = source.Name, Url = url
                });
            }
            if (item.Variants.Count == 0) continue;
            item.Id = item.Variants[0].SourceId + "/" + item.Variants[0].DetailId;
            yield return item;
        }
    }

    private static Record Create(CinemaTitle item, CinemaVariant? watched = null) => new()
    {
        Title = VodCatalog.Label(item.Title, "在线视频"), Section = item.Section, Year = item.Year,
        Keys = item.Variants.OrderByDescending(v => v == watched)
            .Select(v => new Key { Source = v.SourceId, Detail = v.DetailId }).ToList()
    };

    internal bool Favorite(CinemaTitle title) => data.Favorites.Any(e => e.Matches(title));
    internal Record? Position(CinemaTitle title) => data.History.FirstOrDefault(e => e.Matches(title));

    internal void ToggleFavorite(CinemaTitle title)
    {
        if (data.Favorites.RemoveAll(e => e.Matches(title)) == 0) data.Favorites.Insert(0, Create(title));
        Save();
    }

    internal void Forget(CinemaTitle title)
    {
        data.History.RemoveAll(e => e.Matches(title));
        Save();
    }

    internal void Update(CinemaTitle title, CinemaVariant variant, OnlineEntry episode, int elapsed, int duration)
    {
        if (elapsed <= 0 || duration <= 0 || !title.Variants.Contains(variant)) return;
        if (elapsed >= duration && Position(title)?.Resume(variant, episode) is not > 0) return;
        data.History.RemoveAll(e => e.Matches(title));
        if (elapsed < duration)
        {
            var entry = Create(title, variant);
            entry.Episode = VodCatalog.Label(episode.Title, "");
            entry.Elapsed = elapsed;
            entry.Duration = duration;
            data.History.Insert(0, entry);
            if (data.History.Count > 100) data.History.RemoveAt(100);
        }
        Save();
    }

    private static void Guard(string name)
    {
        if ((File.GetAttributes(name) & FileAttributes.ReparsePoint) != 0) throw new IOException();
    }

    private void Save()
    {
        if (Failed) return;
        try
        {
            var json = new JavaScriptSerializer { MaxJsonLength = MaxSize }.Serialize(data);
            var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(json), Entropy, DataProtectionScope.CurrentUser);
            if (bytes.Length > MaxSize) throw new InvalidDataException();
            Guard(Path.GetDirectoryName(path)!);
            string stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    file.Write(bytes, 0, bytes.Length);
                if (File.Exists(path)) { Guard(path); File.Replace(stage, path, null); }
                else File.Move(stage, path);
            }
            finally { if (File.Exists(stage)) File.Delete(stage); }
        }
        catch (Exception ex) when (OnlineSubscriptions.IsStorageError(ex) || ex is InvalidOperationException)
        {
            Failed = true;
        }
    }
}
