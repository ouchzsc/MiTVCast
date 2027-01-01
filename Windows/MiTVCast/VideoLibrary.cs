using Microsoft.Win32.SafeHandles;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using FILETIME = System.Runtime.InteropServices.ComTypes.FILETIME;

namespace MiTVCast;

// Only these two types go on the wire. Paths and file identities stay local.
internal sealed class LibraryItem
{
    public string Id { get; }
    public string Name { get; }
    public bool Folder { get; }
    public long Size { get; }

    internal LibraryItem(string id, LibraryEntry entry)
        : this(id, entry.Name, entry.Folder, entry.Size) { }

    internal LibraryItem(string id, string name, bool folder, long size)
    {
        Id = id;
        Name = name;
        Folder = folder;
        Size = size;
    }
}

internal sealed class LibraryPage
{
    public string Id { get; }
    public int Offset { get; }
    public int Total { get; }
    public IReadOnlyList<LibraryItem> Items { get; }

    internal LibraryPage(string id, int offset, int total, IReadOnlyList<LibraryItem> items)
    {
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
    public const int MaxTorrentSize = 4 * 1024 * 1024;
    private readonly LibraryEntry root;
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

    private static bool IsFileError(Exception e) =>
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
        lock (entries)
        {
            var entry = Resolve(id, false);
            if (entry.IsTorrent) throw Invalid();
            using var pin = entry.Pin();
            return new LibraryVideo(entry, requestId);
        }
    }

    internal byte[]? Thumbnail(string id, CancellationToken token)
    {
        LibraryEntry entry;
        lock (entries) entry = Resolve(id, false);
        token.ThrowIfCancellationRequested();
        return entry.Thumbnail(token);
    }

    // The TV requests a listed metadata ID. Never open a path supplied by the peer.
    public byte[] ReadTorrent(string id, CancellationToken token)
    {
        lock (entries)
        {
            token.ThrowIfCancellationRequested();
            var entry = Resolve(id, false);
            if (!entry.IsTorrent || entry.Size is <= 0 or > MaxTorrentSize) throw Invalid();
            using var pin = entry.Pin();
            using var file = new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!entry.Matches(file.SafeFileHandle) || file.Length != entry.Size) throw LibraryEntry.Changed();
            var bytes = new byte[(int)entry.Size];
            for (int offset = 0; offset < bytes.Length;)
            {
                token.ThrowIfCancellationRequested();
                int read = file.Read(bytes, offset, bytes.Length - offset);
                if (read == 0) throw LibraryEntry.Changed();
                offset += read;
            }
            return bytes;
        }
    }

    public LibraryPage Page(string id, int offset, CancellationToken token, bool includeTorrents = false)
    {
        if (offset < 0 || offset % PageSize != 0) throw Invalid();
        lock (entries)
        {
            token.ThrowIfCancellationRequested();
            var parent = Resolve(id, true);
            using var pin = parent.Pin();
            var children = new List<LibraryEntry>();
            try
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(parent.Path))
                {
                    token.ThrowIfCancellationRequested();
                    if (parent.Child(path, includeTorrents) is LibraryEntry child) children.Add(child);
                }
            }
            catch (Exception e) when (IsFileError(e)) { throw Unavailable(); }
            children.Sort(LibraryEntry.Compare);
            token.ThrowIfCancellationRequested();
            int start = Math.Min(offset, Math.Max(0, children.Count - 1) / PageSize * PageSize);
            var items = new List<LibraryItem>();
            foreach (var child in children.Skip(start).Take(PageSize))
            {
                if (!ids.TryGetValue(child.Path, out var key) || !entries[key].SameObject(child))
                {
                    if (key != null) entries.Remove(key);
                    ids[child.Path] = key = Guid.NewGuid().ToString("D");
                }
                entries[key] = child;
                items.Add(new LibraryItem(key, child));
            }
            return new LibraryPage(id, start, children.Count, items);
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
    internal bool Folder { get; }
    internal bool IsTorrent => !Folder && Name.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase);
    internal string Identity { get; }
    internal long Size { get; }

    private LibraryEntry(LibraryEntry? parent, string path, Info info, bool inside)
    {
        this.parent = parent;
        this.inside = inside;
        Path = path;
        Folder = info.IsFolder;
        Size = Folder ? 0 : info.Length;
        Identity = info.Identity;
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
        return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(identity))).Replace("-", "").ToLowerInvariant();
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

    internal LibraryEntry? Child(string path, bool includeTorrents)
    {
        string name = System.IO.Path.GetFileName(path);
        if (name.StartsWith(".", StringComparison.Ordinal) || name.EndsWith(".", StringComparison.Ordinal) ||
            name.EndsWith(" ", StringComparison.Ordinal) || name.IndexOf(':') >= 0 || name.Any(char.IsControl)) return null;
        using var handle = Open(path);
        if (!Read(handle, true, out var info)) return null;
        var entry = new LibraryEntry(this, path, info, true);
        if (entry.IsTorrent) return includeTorrents && entry.Size <= VideoLibrary.MaxTorrentSize ? entry : null;
        return info.IsFolder || VideoServer.Formats.ContainsKey(System.IO.Path.GetExtension(name)) ? entry : null;
    }

    internal bool SameObject(LibraryEntry other) => Identity == other.Identity && Folder == other.Folder;

    internal bool Matches(SafeFileHandle handle) => Read(handle, inside, out var info) &&
        info.IsFolder == Folder && info.Identity == Identity;

    internal byte[]? Thumbnail(CancellationToken token)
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
                var jpeg = ThumbnailImage.Cover(stream, ext == ".png", token);
                if (jpeg != null) return jpeg;
            }
        }
        if (IsTorrent) return null;
        using var video = new FileStream(media, FileAccess.Read);
        return ThumbnailImage.Video(Path, video, token);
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

    internal static int Compare(LibraryEntry a, LibraryEntry b)
    {
        if (a.Folder != b.Folder) return a.Folder ? -1 : 1;
        int order = StrCmpLogicalW(a.Name, b.Name);
        return order != 0 ? order : string.CompareOrdinal(a.Name, b.Name);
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
            (!inside || (info.Attributes & ignored) == 0) && (info.IsFolder || info.Length > 0);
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
