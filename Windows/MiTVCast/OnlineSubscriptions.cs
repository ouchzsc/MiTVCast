using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MiTVCast;

// Subscription addresses can contain private access tokens. Keep them outside sharing,
// diagnostics and peer profiles, protected by the current Windows account.
internal sealed class OnlineSubscription
{
    public string Name { get; }
    internal Uri Url { get; }

    internal OnlineSubscription(string name, Uri url)
    {
        Name = name;
        Url = url;
    }
}

internal sealed class OnlineSubscriptions
{
    private const int Limit = 64;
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
        foreach (var item in list)
        {
            if (string.IsNullOrWhiteSpace(item.Name) || item.Name.Length > 48 ||
                item.Name.Any(char.IsControl) || OnlineFeed.ValidUrl(item.Url.AbsoluteUri) == null)
                throw new InvalidDataException("请检查订阅名称和地址。");
            if (!urls.Add(item.Url.AbsoluteUri)) throw new InvalidDataException("已添加过这个地址。");
        }
    }

    private static void Guard(string name)
    {
        if ((File.GetAttributes(name) & FileAttributes.ReparsePoint) != 0)
            throw new IOException();
    }

    internal List<OnlineSubscription> Read()
    {
        var result = new List<OnlineSubscription>();
        if (!File.Exists(path)) return result;
        Guard(folder);
        Guard(path);
        if (new FileInfo(path).Length > 1024 * 1024) throw new IOException();
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), entropy, DataProtectionScope.CurrentUser);
        using var stream = new MemoryStream(bytes);
        using var reader = new BinaryReader(stream);
        int count = reader.ReadInt32();
        if (count is < 0 or > Limit) throw new IOException();
        for (int index = 0; index < count; index++)
            result.Add(new OnlineSubscription(reader.ReadString(), OnlineFeed.ValidUrl(reader.ReadString()) ?? throw new IOException()));
        if (stream.Position != stream.Length) throw new IOException();
        Validate(result);
        return result;
    }

    internal void Save(IReadOnlyList<OnlineSubscription> list)
    {
        Validate(list);
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
        {
            writer.Write(list.Count);
            foreach (var item in list)
            {
                writer.Write(item.Name);
                writer.Write(item.Url.AbsoluteUri);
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
