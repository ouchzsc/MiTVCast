using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;

namespace MiTVCast;

// Scoped to the current library. Share a single in-flight request between
// the featured panel and its card. Never put provider URLs in file names.
internal sealed class CinemaImages
{
    private const int Limit = 4 << 20;
    private readonly string folder;
    private readonly SemaphoreSlim slots = new(4);
    private readonly Dictionary<string, Task<BitmapSource?>> active = new();
    private readonly Dictionary<string, BitmapSource> decoded = new();
    private readonly Queue<string> order = new();
    private readonly object disk = new();
    private int space, files;

    internal CinemaImages(string directory) => folder = Path.Combine(directory, "CinemaPosters");

    // Call from the dispatcher. Both file I/O and WIC decoding run off-thread.
    internal async Task<BitmapSource?> GetAsync(Uri url, CancellationToken token)
    {
        string key = url.AbsoluteUri;
        if (decoded.TryGetValue(key, out var hit)) return hit;
        if (active.TryGetValue(key, out var task)) return await task;
        active[key] = task = Task.Run(() => ReadAsync(url, token));
        try
        {
            var value = await task;
            if (value != null && !token.IsCancellationRequested)
            {
                if (order.Count >= 64) decoded.Remove(order.Dequeue());
                order.Enqueue(key);
                decoded[key] = value;
            }
            return value;
        }
        finally { active.Remove(key); }
    }

    private async Task<BitmapSource?> ReadAsync(Uri url, CancellationToken token)
    {
        try
        {
            await slots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                using var hash = SHA256.Create();
                var filename = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(url.AbsoluteUri))).Replace("-", "");
                string path = Path.Combine(folder, filename + ".art");
                var cached = Read(path);
                if (cached != null) return cached;
                var bytes = await CinemaCatalog.PosterAsync(url, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var image = Decode(bytes);
                if (image != null) Write(path, bytes);
                return image;
            }
            finally { slots.Release(); }
        }
        catch (Exception) { return null; } // Missing artwork should never prevent playback.
    }

    internal static BitmapSource? Decode(byte[] bytes)
    {
        if (bytes.Length is < 12 or > Limit) return null;
        if (!(bytes[0] == 0xff && bytes[1] == 0xd8 ||
              bytes[0] == 0x89 && Encoding.ASCII.GetString(bytes, 1, 3) == "PNG" ||
              Encoding.ASCII.GetString(bytes, 0, 3) == "GIF" ||
              Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF" && Encoding.ASCII.GetString(bytes, 8, 4) == "WEBP"))
            return null;
        using var buffer = new MemoryStream(bytes, false);
        var frame = BitmapDecoder.Create(buffer, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
            BitmapCacheOption.None).Frames[0];
        if (frame.PixelWidth is < 1 or > 8192 || frame.PixelHeight is < 1 or > 8192 ||
            frame.PixelWidth * frame.PixelHeight > 36_000_000) return null;
        buffer.Position = 0;
        var image = new BitmapImage();
        image.BeginInit();
        image.StreamSource = buffer;
        image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        image.CacheOption = BitmapCacheOption.OnLoad;
        if (frame.PixelHeight >= frame.PixelWidth) image.DecodePixelHeight = Math.Min(480, frame.PixelHeight);
        else image.DecodePixelWidth = Math.Min(480, frame.PixelWidth);
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static bool Regular(FileSystemInfo info) =>
        (info.Attributes & FileAttributes.ReparsePoint) == 0;

    private BitmapSource? Read(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (file.Exists && Regular(file.Directory!.Parent!) && Regular(file.Directory) && Regular(file) &&
                file.Length is > 0 and <= Limit && file.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-7))
                return Decode(File.ReadAllBytes(path));
        }
        catch (Exception) { /* Replace damaged entries on a successful download. */ }
        return null;
    }

    private void Write(string path, byte[] data)
    {
        lock (disk)
        {
            try
            {
                if (!Regular(new DirectoryInfo(folder).Parent!) || !Regular(Directory.CreateDirectory(folder))) return;
                if (space < data.Length || files <= 0)
                {
                    space = 128 << 20;
                    files = 2048;
                    foreach (var entry in new DirectoryInfo(folder).EnumerateFiles("*.art")
                        .Where(f => f.Name.Length == 68 && Regular(f)).OrderByDescending(f => f.LastWriteTimeUtc))
                    {
                        if (files <= 256 || space - entry.Length < 32 << 20 || entry.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-7))
                            entry.Delete();
                        else { space -= (int)entry.Length; files--; }
                    }
                }
                if (File.Exists(path) && Regular(new FileInfo(path))) File.Delete(path);
                using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                file.Write(data, 0, data.Length);
                space -= data.Length;
                files--;
            }
            catch (Exception ex) when (OnlineSubscriptions.IsStorageError(ex)) { /* Optional cache. */ }
        }
    }
}
