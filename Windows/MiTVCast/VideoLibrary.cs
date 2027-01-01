using Microsoft.Win32.SafeHandles;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FILETIME = System.Runtime.InteropServices.ComTypes.FILETIME;

namespace MiTVCast;

// Only these two types go on the wire. Paths and file identities stay local.
internal sealed class LibraryItem
{
    public string Id { get; }
    public string Name { get; }
    public bool Folder { get; }
    public long Size { get; }
    public int? Episodes { get; }

    internal LibraryItem(string id, LibraryEntry entry)
        : this(id, entry.DisplayName, entry.Folder, entry.Size, entry.Episodes) { }

    internal LibraryItem(string id, string name, bool folder, long size, int? episodes = null)
    {
        Id = id;
        Name = name;
        Folder = folder;
        Size = size;
        Episodes = episodes;
    }
}

internal sealed class LibraryPage
{
    public string Id { get; }
    public int Offset { get; }
    public int Total { get; }
    public IReadOnlyList<LibraryItem> Items { get; }
    public bool SupportsBackdrop { get; }

    internal bool OffersBackdrop(string id) => SupportsBackdrop &&
        Items.Any(i => i.Id == id && (!i.Folder || i.Episodes != null));

    internal LibraryPage(string id, int offset, int total, IReadOnlyList<LibraryItem> items, bool supportsBackdrop = false)
    {
        SupportsBackdrop = supportsBackdrop;
        Id = id;
        Offset = offset;
        Total = total;
        Items = items;
    }
}

internal sealed class LibraryVideo
{
    private readonly LibraryEntry entry;
    internal LibraryVideo(LibraryEntry entry, string? requestId)
    {
        this.entry = entry;
        RequestId = requestId;
    }
    public string Path => entry.Path;
    public string? RequestId { get; }

    // Keep this pin alive while a helper such as FFmpeg reopens the file by name.
    public IDisposable Pin() => entry.Pin();

    public void Validate(FileStream file)
    {
        using var pin = Pin();
        if (!Path.Equals(file.Name, StringComparison.OrdinalIgnoreCase) || !entry.Matches(file.SafeFileHandle))
            throw LibraryEntry.Changed();
    }
}

internal sealed class VideoLibrary
{
    public const int PageSize = 32;
    private readonly LibraryEntry root;
    // Only page scans acquire this gate. Playback and artwork resolve an already published ID
    // under the short entries lock, even while the next page is being enumerated.
    private readonly object pageGate = new();
    private readonly Dictionary<string, string> ids = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LibraryEntry> entries = new(StringComparer.Ordinal);
    public string Root => root.Path;
    public string RootIdentity => root.Identity;

    public VideoLibrary(string root)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(root) || root.Length < 3 || root[1] != ':' ||
                (root[2] != '\\' && root[2] != '/') || root.IndexOf(':', 2) >= 0)
                throw Unavailable();
            var folder = new DirectoryInfo(root);
            if (new DriveInfo(folder.Root.FullName).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.CDRom))
                throw Unavailable();
            this.root = LibraryEntry.OpenRoot(folder);
        }
        catch (Exception e) when (IsFileError(e)) { throw Unavailable(); }
    }

    internal static bool IsFileError(Exception e) =>
        e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException;

    private static IOException Unavailable() => new("无法访问共享目录，请在电脑上重新选择。");
    private static IOException Invalid() => new("项目已失效，请返回上一级并刷新。");

    private LibraryEntry Resolve(string id, bool folder)
    {
        if (id == "" && folder) return root;
        if (id == null || !entries.TryGetValue(id, out var entry) || entry.Folder != folder) throw Invalid();
        return entry;
    }

    public LibraryVideo Video(string id, string? requestId = null)
    {
        LibraryEntry entry;
        lock (entries) entry = Resolve(id, false);
        using var pin = entry.Pin();
        // A concurrent refresh may have retired this ID while the handles were opening.
        lock (entries) if (!entries.ContainsKey(id)) throw Invalid();
        return new LibraryVideo(entry, requestId);
    }

    internal bool IsCollection(string id)
    {
        lock (entries) return id != null && entries.TryGetValue(id, out var entry) && entry.Cover != null;
    }

    internal byte[]? Thumbnail(string id, CancellationToken token, ThumbnailProfile profile = ThumbnailProfile.Legacy)
    {
        token.ThrowIfCancellationRequested();
        LibraryEntry entry;
        lock (entries)
        {
            if (id == null || !entries.TryGetValue(id, out var listed)) throw Invalid();
            entry = listed.Folder ? listed.Cover ?? throw Invalid() : listed;
        }
        return entry.Thumbnail(token, profile);
    }

    public LibraryPage Page(string id, int offset, CancellationToken token)
    {
        if (offset < 0 || offset % PageSize != 0) throw Invalid();
        lock (pageGate)
        {
            token.ThrowIfCancellationRequested();
            LibraryEntry parent;
            lock (entries) parent = Resolve(id, true);
            using var pin = parent.Pin();
            var children = new List<LibraryEntry>();
            var promotedFolders = new List<(string Id, LibraryEntry Entry)>();
            bool sortFilms;
            try
            {
                var direct = parent.Children(token);
                LibraryEntry.MergeSeason(direct, token);
                bool season = direct.Any(x => x.IsEpisode);
                sortFilms = !parent.IsRecordingFolder && (id == "" || !season);
                foreach (var child in direct)
                {
                    token.ThrowIfCancellationRequested();
                    if (child.Folder && child.PromotedChildren(token, !season) is { } promoted)
                    {
                        children.AddRange(promoted);
                        // An earlier page might have shown this as a collection.
                        if (ids.TryGetValue(child.Path, out var old)) promotedFolders.Add((old, child));
                    }
                    else children.Add(child);
                }
            }
            catch (Exception e) when (IsFileError(e)) { throw Unavailable(); }
            // Sort the merged list once at the source. TV and computer clients receive
            // the same page boundaries, including films lifted out of their folders.
            children.Sort(sortFilms ? LibraryEntry.CompareFilms : LibraryEntry.Compare);
            token.ThrowIfCancellationRequested();
            int start = Math.Min(offset, Math.Max(0, children.Count - 1) / PageSize * PageSize);
            var items = new List<LibraryItem>();
            lock (entries)
            {
                foreach (var (old, folder) in promotedFolders)
                    if (entries[old].SameObject(folder)) entries[old] = folder;
                for (int i = start; i < children.Count && items.Count < PageSize; i++)
                {
                    var child = children[i];
                    if (!ids.TryGetValue(child.Path, out var key) || !entries[key].SameObject(child))
                    {
                        if (key != null) entries.Remove(key);
                        ids[child.Path] = key = Guid.NewGuid().ToString("D");
                    }
                    entries[key] = child;
                    items.Add(new LibraryItem(key, child));
                }
            }
            return new LibraryPage(id, start, children.Count, items, supportsBackdrop: true);
        }
    }
}

// FILE_FLAG_OPEN_REPARSE_POINT applies only to the final component. Open from the drive
// downwards and deny delete-sharing so an ancestor cannot be renamed out from under us.
internal sealed class LibraryEntry
{
    private readonly LibraryEntry? parent;
    private readonly bool inside;
    internal string Path { get; }
    internal string Name => System.IO.Path.GetFileName(Path);
    internal string DisplayName => label ?? Name;
    internal bool Folder { get; }
    internal bool IsEpisode => series != null;
    internal int? Episodes { get; private set; }
    internal LibraryEntry? Cover { get; private set; }
    internal string Identity { get; }
    internal long Size { get; }

    // Require an explicit episode marker. Years, dates, resolution and part numbers alone are not episodes.
    private static readonly Regex Episode = new(
        @"(?<![a-z0-9])(?:(?:s(?:eason)?[\s._-]*(?<s>[0-9]{1,2})[\s._-]*)?e(?:p(?:isode)?)?[\s._-]*(?<e>[0-9]{1,3})(?:v[0-9]+)?|(?<s>[0-9]{1,2})x(?<e>[0-9]{2}))(?![a-z0-9])" +
        @"|第\s*(?<e>[0-9]{1,4}|[零〇一二三四五六七八九十百两]{1,6})\s*[集话話回期]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Extra = new(
        @"(?<![\p{L}0-9])(?:广告|廣告|预告片?|預告片?|样片|樣片|花絮)(?!\p{L})|(?<![a-z0-9])(?:ads?|sample|trailer|featurette|ncop|nced)(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    internal static bool IsExtraTitle(string title) => Extra.IsMatch(title);
    private static readonly Regex MovieYear = new(@"\((?:18|19|20)[0-9]{2}\)|（(?:18|19|20)[0-9]{2}）");
    private static readonly Regex ExtrasFolder = new(
        @"^(?:trailers?|extras?|samples?|featurettes?|附片|花絮|预告片?|預告片?|样片|樣片)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly bool extra;
    private int releaseYear;
    internal bool IsRecordingFolder => Name.Equals("Captures", StringComparison.OrdinalIgnoreCase)
        || Name is "捕获" or "录屏" or "屏幕录制";

    // Year inference is separate from the rules for flattening a directory. A bare
    // number in a title must never cause a previously grouped folder to disappear.
    private const string YearDigits = @"(?:188[89]|189[0-9]|(?:19|20)[0-9]{2})";
    private static readonly Regex TaggedYear = new(
        @"(?:\(\s*(?<year>" + YearDigits + @")\s*\)|（\s*(?<year>" + YearDigits + @")\s*）|" +
        @"\[\s*(?<year>" + YearDigits + @")\s*\]|【\s*(?<year>" + YearDigits + @")\s*】)");
    private static readonly Regex BareYear = new(
        @"(?<=[\s._-])" + YearDigits + @"(?=$|[\s._-])");
    private static readonly Regex DimensionsOrDate = new(
        @"\d{3,5}\s*[xX×*]\s*\d{3,5}|\d{4}[-_. /年]\d{1,2}[-_. /月]\d{1,2}(?!\d)|\d{1,2}[-_. /]\d{1,2}[-_. /]\d{4}");

    internal static int FilmYear(string title)
    {
        var tag = TaggedYear.Match(title);
        if (tag.Success) return int.Parse(tag.Groups["year"].Value);
        // "2001 太空漫游" is a title, whereas "Film.2025.1080p" has a release year.
        if (!BareYear.IsMatch(title)) return 0;
        string clean = DimensionsOrDate.Replace(title, " ").Trim(' ', '.', '_', '-');
        var year = BareYear.Match(clean);
        return year.Success ? int.Parse(year.Value) : 0;
    }

    internal static string WithoutTrailingYearTag(string title)
    {
        var tag = TaggedYear.Match(title);
        return tag.Success && tag.Index + tag.Length == title.Length ? title.Substring(0, tag.Index).TrimEnd() : title;
    }

    private readonly int episodeOrder = int.MaxValue;
    private readonly string? series;
    private string? label;

    private static int Number(string digits)
    {
        if (int.TryParse(digits, out int number)) return number;
        int result = 0, current = 0;
        foreach (char c in digits)
        {
            if (c is '十' or '百')
            {
                result += Math.Max(1, current) * (c == '十' ? 10 : 100);
                current = 0;
            }
            else current = c == '两' ? 2 : Math.Max(0, "零一二三四五六七八九".IndexOf(c));
        }
        return result + current;
    }

    private LibraryEntry(LibraryEntry? parent, string path, Info info, bool inside)
    {
        this.parent = parent;
        this.inside = inside;
        Path = path;
        Folder = info.IsFolder;
        Size = Folder ? 0 : info.Length;
        Identity = info.Identity;
        if (!Folder && VideoServer.Formats.ContainsKey(System.IO.Path.GetExtension(path)))
        {
            string stem = System.IO.Path.GetFileNameWithoutExtension(path);
            extra = IsExtraTitle(stem);
            var match = Episode.Match(stem);
            if (!extra && match.Success)
            {
                episodeOrder = (match.Groups["s"].Success ? Number(match.Groups["s"].Value) : 1) * 10000
                    + Number(match.Groups["e"].Value);
                series = stem.Substring(0, match.Index).Trim(' ', '.', '-', '_', '[', '(');
            }
            else if (!extra) releaseYear = FilmYear(stem);
        }
    }

    // The caller holds a pin for this directory. Inspect real children, never a projection of a child page.
    internal List<LibraryEntry> Children(CancellationToken token)
    {
        var result = new List<LibraryEntry>();
        try
        {
            foreach (var candidate in new DirectoryInfo(Path).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                // Skip non-video files using the enumeration hint. Never grant access from it:
                // Child still opens the entry and checks its real type, attributes and extension.
                if (candidate is FileInfo && !VideoServer.Formats.ContainsKey(candidate.Extension)) continue;
                if (Child(candidate.FullName) is { } child) result.Add(child);
            }
        }
        catch (Exception ex) when (ex is PathTooLongException or ArgumentException or NotSupportedException)
        {
            // Some names can be enumerated as strings but not materialized as FileSystemInfo on .NET 4.8.
            result.Clear();
            foreach (string path in Directory.EnumerateFileSystemEntries(Path))
            {
                token.ThrowIfCancellationRequested();
                if (Child(path) is { } child) result.Add(child);
            }
        }
        return result;
    }

    private List<LibraryEntry>? Inspect(CancellationToken token)
    {
        try
        {
            using var pin = Pin();
            return Children(token);
        }
        catch (Exception ex) when (VideoLibrary.IsFileError(ex))
        {
            // Keep an inaccessible folder opaque. Never infer its contents from a partial scan.
            return null;
        }
    }

    // A split season may have one more directory. Merge only unambiguous, unique episodes.
    // Called both for the parent card and for the page inside it, never recursively.
    internal static void MergeSeason(List<LibraryEntry> items, CancellationToken token)
    {
        var first = items.FirstOrDefault(x => x.series != null);
        if (first == null || string.IsNullOrEmpty(first.series)) return;
        var folders = items.Where(x => x.Folder).Take(2).ToArray();
        if (folders.Length != 1 || items.Any(x => !x.Folder && !x.extra && x.series == null)) return;
        var more = folders[0].Inspect(token);
        if (more == null || more.Count == 0 || more.Any(x => x.series == null)) return;
        var numbers = new HashSet<int>();
        foreach (var item in items.Where(x => x.series != null).Concat(more))
        {
            if (!string.Equals(first.series, item.series, StringComparison.OrdinalIgnoreCase) ||
                item.episodeOrder / 10000 != first.episodeOrder / 10000 || !numbers.Add(item.episodeOrder)) return;
        }
        items.Remove(folders[0]);
        items.AddRange(more);
    }

    private void SetCover(List<LibraryEntry> videos)
    {
        if (videos.Count == 0) return;
        Episodes = videos.Count(item => item.series != null);
        // Use the collection's own year, including finales made up of specials rather than
        // numbered episodes. Incidental years in individual episode titles do not count.
        if (!IsRecordingFolder) releaseYear = FilmYear(Name);
        Cover = videos.Aggregate((a, b) => Compare(a, b) <= 0 ? a : b);
    }

    internal List<LibraryEntry>? PromotedChildren(CancellationToken token, bool allowPromotion)
    {
        var items = Inspect(token);
        if (items == null) return null;
        MergeSeason(items, token);
        var videos = items.Where(x => !x.Folder).ToList();
        if (videos.Count == 0) return null;
        if (allowPromotion && !IsRecordingFolder && videos.All(x => x.series == null))
        {
            bool feature = videos.Any(x => !x.extra && MovieYear.IsMatch(x.Name));
            if (videos.Count == items.Count && (videos.Count == 1 || feature))
            {
                if (videos.Count == 1 && !videos[0].extra && videos[0].releaseYear == 0)
                    videos[0].releaseYear = FilmYear(Name);
                // A dated sample promoted alongside its feature belongs in that year,
                // behind the feature. A standalone trailer still stays at the end.
                if (feature && videos.Any(x => x.extra))
                {
                    var years = new HashSet<int>(videos.Where(x => !x.extra).Select(x => x.releaseYear));
                    foreach (var clip in videos.Where(x => x.extra))
                    {
                        int year = FilmYear(clip.Name);
                        if (years.Contains(year)) clip.releaseYear = year;
                    }
                }
                return videos;
            }
            if (feature && videos.Count == 1 && items.Count == 2)
            {
                var extras = items.Single(x => x.Folder);
                if (ExtrasFolder.IsMatch(extras.Name) && extras.Inspect(token) is { } clips &&
                    clips.All(x => !x.Folder && x.series == null))
                {
                    extras.label = System.IO.Path.GetFileNameWithoutExtension(videos[0].Name) + " · 附片";
                    extras.SetCover(clips);
                    extras.releaseYear = videos[0].releaseYear;
                    return items;
                }
            }
        }
        SetCover(videos);
        return null;
    }

    internal static IOException Changed() => new("文件或文件夹已更改，请刷新后重试。");

    // Use the pinned file, not the expiring library ID or the per-cast URL.
    internal static string MediaId(FileStream file)
    {
        if (!GetFileInformationByHandle(file.SafeFileHandle, out var info) || info.IsFolder)
            throw Changed();
        var identity = FormattableString.Invariant(
            $"MiTVCast-win-v1\0{file.Name.ToUpperInvariant()}\0{info.Identity}:{info.Length}:{info.Written.dwHighDateTime:X8}{info.Written.dwLowDateTime:X8}");
        using var sha = SHA256.Create();
        var id = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(identity))).Replace("-", "").ToLowerInvariant();
        return ResumeAliases.Resolve(id);
    }

    internal static LibraryEntry OpenRoot(DirectoryInfo folder)
    {
        var components = new Stack<string>();
        for (DirectoryInfo? part = folder; part != null; part = part.Parent) components.Push(part.FullName);
        using var pins = new Pins();
        LibraryEntry? entry = null;
        foreach (string part in components)
        {
            var handle = pins.Add(part);
            if (!Read(handle, false, out var info) || !info.IsFolder) throw Changed();
            entry = new LibraryEntry(entry, part, info, false);
        }
        return entry!;
    }

    private LibraryEntry? Child(string path)
    {
        string name = System.IO.Path.GetFileName(path);
        if (name.StartsWith(".", StringComparison.Ordinal) || name.EndsWith(".", StringComparison.Ordinal) ||
            name.EndsWith(" ", StringComparison.Ordinal) || name.IndexOf(':') >= 0 || name.Any(char.IsControl)) return null;
        using var handle = Open(path);
        if (!Read(handle, true, out var info)) return null;
        var entry = new LibraryEntry(this, path, info, true);
        return info.IsFolder || VideoServer.Formats.ContainsKey(System.IO.Path.GetExtension(name)) ? entry : null;
    }

    internal bool SameObject(LibraryEntry other)
    {
        // A promoted video can retain its own file ID across a move into a replaced parent.
        LibraryEntry? a = this, b = other;
        while (!ReferenceEquals(a, b))
        {
            if (a == null || b == null || a.Identity != b.Identity || a.Folder != b.Folder) return false;
            a = a.parent;
            b = b.parent;
        }
        return true;
    }

    internal bool Matches(SafeFileHandle handle) => Read(handle, inside, out var info) &&
        info.IsFolder == Folder && info.Identity == Identity;

    internal byte[]? Thumbnail(CancellationToken token, ThumbnailProfile profile)
    {
        if (Folder || parent == null) return null;
        // Pin the media and every ancestor throughout decoding, including when a local tool
        // reopens by name. Only exact siblings qualify, never poster.jpg or an 8.3 alias.
        using var pin = Pin();
        using var media = Open(Path);
        if (!Read(media, true, out var source) || source.Identity != Identity || source.Length != Size ||
            source.Links != 1 || source.IsFolder) return null;
        foreach (string ext in new[] { ".jpg", ".jpeg", ".png" })
        {
            token.ThrowIfCancellationRequested();
            string candidate = System.IO.Path.ChangeExtension(Name, ext);
            foreach (string sibling in Directory.EnumerateFiles(parent.Path, candidate))
            {
                if (!string.Equals(System.IO.Path.GetFileName(sibling), candidate, StringComparison.OrdinalIgnoreCase)) continue;
                using var image = Open(sibling);
                if (!Read(image, true, out var info) || info.IsFolder || info.Links != 1 ||
                    info.Length > ThumbnailImage.MaxCoverBytes) continue;
                using var stream = new FileStream(image, FileAccess.Read);
                var jpeg = ThumbnailImage.Cover(stream, ext == ".png", token, profile);
                if (jpeg != null) return jpeg;
            }
        }
        using var video = new FileStream(media, FileAccess.Read);
        return ThumbnailImage.Video(Path, video, token, profile);
    }

    internal IDisposable Pin()
    {
        var chain = new Stack<LibraryEntry>();
        for (LibraryEntry? entry = this; entry != null; entry = entry.parent) chain.Push(entry);
        var pins = new Pins();
        try
        {
            foreach (var entry in chain)
                if (!entry.Matches(pins.Add(entry.Path))) throw Changed();
            return pins;
        }
        catch { pins.Dispose(); throw; }
    }

    private sealed class Pins : IDisposable
    {
        private readonly Stack<SafeFileHandle> handles = new();
        internal SafeFileHandle Add(string path)
        {
            var handle = Open(path);
            handles.Push(handle);
            return handle;
        }
        public void Dispose()
        {
            while (handles.Count > 0) handles.Pop().Dispose();
        }
    }

    internal static int CompareFilms(LibraryEntry a, LibraryEntry b)
    {
        int year = b.releaseYear.CompareTo(a.releaseYear);
        if (year != 0) return year;
        // A promoted extras directory uses the feature's date and follows the main titles.
        int bonus = (a.label != null).CompareTo(b.label != null);
        return bonus != 0 ? bonus : Compare(a, b);
    }

    internal static int Compare(LibraryEntry a, LibraryEntry b)
    {
        if (a.Folder != b.Folder) return a.Folder ? -1 : 1;
        int order = a.episodeOrder.CompareTo(b.episodeOrder);
        if (order == 0) order = a.extra.CompareTo(b.extra);
        if (order == 0) order = StrCmpLogicalW(a.DisplayName, b.DisplayName);
        if (order == 0) order = string.CompareOrdinal(a.DisplayName, b.DisplayName);
        return order != 0 ? order : string.CompareOrdinal(a.Path, b.Path);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Info
    {
        internal FileAttributes Attributes;
        internal FILETIME Created, Accessed, Written;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        internal bool IsFolder => (Attributes & FileAttributes.Directory) != 0;
        internal long Length => ((long)SizeHigh << 32) | SizeLow;
        internal string Identity => $"{Volume:X8}{IndexHigh:X8}{IndexLow:X8}{Created.dwHighDateTime:X8}{Created.dwLowDateTime:X8}";
    }

    private static bool Read(SafeFileHandle handle, bool inside, out Info info)
    {
        info = default;
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out info)) return false;
        const FileAttributes ignored = FileAttributes.Hidden | FileAttributes.System | FileAttributes.Offline;
        return (info.Attributes & FileAttributes.ReparsePoint) == 0 &&
            (!inside || (info.Attributes & ignored) == 0) && (info.IsFolder || info.Length > 0 && info.Links == 1);
    }

    private static SafeFileHandle Open(string path)
    {
        const uint readData = 1, readAttributes = 0x80, openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        return CreateFileW(path, readData | readAttributes, FileShare.Read, IntPtr.Zero,
            FileMode.Open, openReparsePoint | backupSemantics, IntPtr.Zero);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out Info info);

    [DllImport("shlwapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int StrCmpLogicalW(string a, string b);
}
