using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MiTVCast;

// Subscription addresses can contain private access tokens. Keep them outside sharing,
// diagnostics and peer profiles, protected by the current Windows account.
internal sealed class OnlineSubscription
{
    public string Name { get; }
    public bool IsLocal => Playlist != null;
    internal Uri Url { get; }
    internal string? Playlist { get; }

    internal OnlineSubscription(string name, Uri url)
    {
        Name = name;
        Url = url;
    }

    internal OnlineSubscription(string name, Guid id, string playlist)
        : this(name, new Uri("mitvcast-m3u://" + id.ToString("N"))) => Playlist = playlist;

    internal static OnlineSubscription Import(string name, string playlist, bool live)
    {
        ValidateName(name);
        OnlineFeed.Imported(playlist, live, CancellationToken.None);
        return new OnlineSubscription(name, Guid.NewGuid(), playlist);
    }

    internal static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 48 || name.Any(char.IsControl))
            throw new InvalidDataException("请输入 1 至 48 个字符的订阅名称。");
    }
}

internal sealed class OnlineSubscriptions
{
    private const int Limit = 64;
    private const int WithSnapshots = -2; // Legacy stores begin with a non-negative count.
    private const int MaxSnapshots = 16 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string path;
    private readonly byte[] entropy;
    private readonly string folder;

    internal OnlineSubscriptions(string folder, bool live)
    {
        this.folder = folder;
        var file = live ? "online-live.bin" : "online-vod.bin";
        path = Path.Combine(folder, file);
        entropy = Encoding.ASCII.GetBytes("MiTVCast/1/" + file);
    }

    private static void Validate(IReadOnlyList<OnlineSubscription> list)
    {
        if (list.Count > Limit) throw new InvalidDataException("最多可保存 64 个订阅。");
        var urls = new HashSet<string>(StringComparer.Ordinal);
        int remaining = MaxSnapshots;
        foreach (var item in list)
        {
            OnlineSubscription.ValidateName(item.Name);
            if (item.Playlist is string text)
            {
                int size = Utf8.GetByteCount(text);
                if (size is 0 or > OnlineFeed.MaxBytes || (remaining -= size) < 0)
                    throw new InvalidDataException("单个列表不能超过 4 MB，同一分类的导入列表合计不能超过 16 MB。");
            }
            else if (!item.Url.IsAbsoluteUri || OnlineFeed.ValidUrl(item.Url.AbsoluteUri) == null)
                throw new InvalidDataException("请检查订阅名称和地址。");
            if (!urls.Add(item.Url.AbsoluteUri)) throw new InvalidDataException("已添加过这个地址。");
        }
    }

    internal static string ReadPlaylist(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || path.Length < 4 || path[1] != ':' ||
                path[2] is not ('\\' or '/') || path.IndexOf(':', 2) >= 0 ||
                Path.GetExtension(path).ToLowerInvariant() is not (".m3u" or ".m3u8") ||
                Regex.IsMatch(Path.GetFileName(path), @"^(CON|CONIN\$|CONOUT\$|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³]) *\.",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
                new DriveInfo(path.Substring(0, 3)).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.CDRom))
                throw new InvalidDataException("请选择本机的 .m3u 或 .m3u8 文件。");
            var file = new FileInfo(path);
            using var pin = LibraryEntry.OpenRoot(file.Directory!).Pin();
            if ((file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory |
                FileAttributes.Device | FileAttributes.Offline)) != 0) throw new IOException();
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
            Guard(file.FullName);
            if (stream.Length is <= 0 or > OnlineFeed.MaxBytes)
                throw new InvalidDataException("请选择非空且不超过 4 MB 的 M3U 文件。");
            using var reader = new BinaryReader(stream);
            return Utf8.GetString(reader.ReadBytes((int)stream.Length)).TrimStart('\uFEFF');
        }
        catch (DecoderFallbackException) { throw new InvalidDataException("请将 M3U 文件另存为 UTF-8 编码后重试。"); }
        catch (Exception e) when (VideoLibrary.IsFileError(e))
        {
            throw new InvalidDataException("无法读取列表，请选择可访问的本机 M3U 文件。");
        }
    }

    private static void Guard(string name)
    {
        if ((File.GetAttributes(name) & FileAttributes.ReparsePoint) != 0)
            throw new IOException();
    }

    // The retired TV catalogue reader kept its grants separately from the
    // subscriptions, library and general LAN permissions.
    internal static void RemoveOldReaderGrants(string directory)
    {
        var file = Path.Combine(directory, "vod-share.bin");
        if (!File.Exists(file)) return;
        try
        {
            Guard(directory);
            Guard(file);
            File.Delete(file);
        }
        catch (Exception error) when (IsStorageError(error)) { /* No reader consumes this file anymore. */ }
    }

    internal List<OnlineSubscription> Read()
    {
        var result = new List<OnlineSubscription>();
        if (!File.Exists(path)) return result;
        Guard(folder);
        Guard(path);
        if (new FileInfo(path).Length > MaxSnapshots + 1024 * 1024) throw new IOException();
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), entropy, DataProtectionScope.CurrentUser);
        using var stream = new MemoryStream(bytes);
        using var reader = new BinaryReader(stream, Utf8);
        int count = reader.ReadInt32();
        bool snapshots = count == WithSnapshots;
        if (snapshots) count = reader.ReadInt32();
        if (count is < 0 or > Limit) throw new IOException();
        for (int index = 0; index < count; index++)
        {
            string name = reader.ReadString();
            result.Add(snapshots && reader.ReadBoolean()
                ? new OnlineSubscription(name, new Guid(reader.ReadBytes(16)), reader.ReadString())
                : new OnlineSubscription(name, OnlineFeed.ValidUrl(reader.ReadString()) ?? throw new IOException()));
        }
        if (stream.Position != stream.Length) throw new IOException();
        Validate(result);
        return result;
    }

    internal void Save(IReadOnlyList<OnlineSubscription> list)
    {
        Validate(list);
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Utf8, true))
        {
            bool snapshots = list.Any(item => item.Playlist != null);
            if (snapshots) writer.Write(WithSnapshots);
            writer.Write(list.Count);
            foreach (var item in list)
            {
                writer.Write(item.Name);
                if (snapshots) writer.Write(item.Playlist != null);
                if (item.Playlist != null) writer.Write(Guid.ParseExact(item.Url.Host, "N").ToByteArray());
                writer.Write(item.Playlist ?? item.Url.AbsoluteUri);
            }
        }
        var bytes = ProtectedData.Protect(stream.ToArray(), entropy, DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(folder);
        Guard(folder);
        string stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write(bytes, 0, bytes.Length);
            if (File.Exists(path))
            {
                Guard(path);
                File.Replace(stage, path, null);
            }
            else File.Move(stage, path);
        }
        finally { if (File.Exists(stage)) File.Delete(stage); }
    }

    internal static bool IsStorageError(Exception e) => e is IOException or UnauthorizedAccessException or
        CryptographicException or InvalidDataException or ArgumentException or FormatException or System.Security.SecurityException;
}
