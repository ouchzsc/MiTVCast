using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace MiTVCast;

internal sealed class LibraryPlayback
{
    public bool Active { get; }
    public bool Paused { get; }
    public int Elapsed { get; }
    public int Duration { get; }

    public LibraryPlayback(bool active, bool paused, int elapsed, int duration)
    {
        Active = active;
        Paused = paused;
        Elapsed = elapsed;
        Duration = duration;
    }

    internal static LibraryPlayback Ended { get; } = new(false, false, 0, 0);

    internal string Encode() => FormattableString.Invariant(
        $"state,{(Active ? 1 : 0)},{(Paused ? 1 : 0)},{Elapsed},{Duration}");

    internal static LibraryPlayback Parse(string response)
    {
        var p = response.Split(',');
        if (p.Length != 5 || p[0] != "state" || p[1] is not ("0" or "1") ||
            p[2] is not ("0" or "1") || p[1] == "0" && p[2] == "1" ||
            !int.TryParse(p[3], NumberStyles.None, CultureInfo.InvariantCulture, out int elapsed) ||
            !int.TryParse(p[4], NumberStyles.None, CultureInfo.InvariantCulture, out int duration))
            throw new IOException("无法读取电视播放进度。");
        return new LibraryPlayback(p[1] == "1", p[2] == "1", elapsed, duration);
    }
}

// Only opaque IDs and display metadata cross the wire. Never deserialize a remote path.
internal static class DesktopLibraryWire
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static IOException Invalid() => new("无法读取共享视频，请刷新后重试。");
    private static byte[] Encode(object value) => Utf8.GetBytes(new JavaScriptSerializer().Serialize(value));

    internal static byte[] Page(LibraryPage page) => Encode(new
    {
        id = page.Id, offset = page.Offset, total = page.Total, backdrop = 1,
        items = page.Items.Select(i => Item(i, true)).ToArray()
    });

    // Legacy TVs require exactly four fields. Omission is distinct from a collection with zero episodes.
    internal static object Item(LibraryItem item, bool supportsEpisodes)
    {
        var fields = new Dictionary<string, object>
        {
            ["id"] = item.Id, ["name"] = TVMessage.Clean(item.Name, "未命名"),
            ["folder"] = item.Folder, ["size"] = item.Size
        };
        if (supportsEpisodes && item.Folder && item.Size == 0 && item.Episodes is int count && count >= 0)
            fields["episodes"] = count;
        return fields;
    }

    // JSON encoders may escape every slash in the Base64 payload. This larger envelope
    // is limited to art replies. Check the decoded JPEG separately, including padding.
    private const int MaxBase64Chars = (ThumbnailImage.MaxDesktopJpegBytes + 2) / 3 * 4;
    private const int MaxArtJsonBytes = 2 * MaxBase64Chars + 256;

    internal static byte[] Art((byte[]? Image, int Duration) preview)
    {
        if (preview.Image is { Length: > ThumbnailImage.MaxDesktopJpegBytes } || preview.Duration < 0) throw Invalid();
        return Encode(new
        {
            image = preview.Image == null ? null : Convert.ToBase64String(preview.Image), duration = preview.Duration
        });
    }

    private static Dictionary<string, object> Fields(byte[] bytes, int limit = 128 * 1024)
    {
        try
        {
            var parser = new JavaScriptSerializer { MaxJsonLength = limit, RecursionLimit = 5 };
            if (bytes.Length > parser.MaxJsonLength ||
                parser.DeserializeObject(Utf8.GetString(bytes)) is not Dictionary<string, object> fields)
                throw Invalid();
            return fields;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException or OverflowException)
        {
            throw Invalid();
        }
    }

    internal static LibraryPage ReadPage(byte[] bytes, string folder, int requestedOffset)
    {
        var fields = Fields(bytes);
        if (fields.ContainsKey("episodes") || !fields.TryGetValue("id", out var parent) || parent as string != folder ||
            !fields.TryGetValue("offset", out var start) || start is not int offset ||
            !fields.TryGetValue("total", out var n) || n is not int total || total < 0 ||
            offset != Math.Min(requestedOffset, Math.Max(0, total - 1) / VideoLibrary.PageSize * VideoLibrary.PageSize) ||
            !fields.TryGetValue("items", out var value) || value is not System.Collections.IList rows ||
            rows.Count != Math.Min(total - offset, VideoLibrary.PageSize)) throw Invalid();
        var items = new List<LibraryItem>();
        var ids = new HashSet<Guid>();
        foreach (var row in rows)
        {
            if (row is not Dictionary<string, object> item ||
                !item.TryGetValue("id", out var key) || key is not string id ||
                id.Length != 36 || !Guid.TryParseExact(id, "D", out var guid) || guid == Guid.Empty || !ids.Add(guid) ||
                !item.TryGetValue("name", out var title) || title is not string name ||
                !item.TryGetValue("folder", out var flag) || flag is not bool directory ||
                !item.TryGetValue("size", out var number) || number is not (int or long)) throw Invalid();
            long size = Convert.ToInt64(number);
            if (directory ? size != 0 : size <= 0) throw Invalid();
            int? episodes = null;
            if (item.TryGetValue("episodes", out var count))
            {
                if (!directory || count is not int valueCount || valueCount < 0) throw Invalid();
                episodes = valueCount;
            }
            items.Add(new LibraryItem(id, TVMessage.Clean(name, "未命名"), directory, size, episodes));
        }
        bool backdrop = fields.TryGetValue("backdrop", out var capability) && capability is 1;
        return new LibraryPage(folder, offset, total, items, backdrop);
    }

    internal static (byte[]? Image, int Duration) ReadArt(byte[] bytes)
    {
        var fields = Fields(bytes, MaxArtJsonBytes);
        if (!fields.TryGetValue("duration", out var n) || n is not int duration || duration < 0)
            throw Invalid();
        if (!fields.TryGetValue("image", out var data) || data == null) return (null, duration);
        if (data is not string image || image.Length > MaxBase64Chars) throw Invalid();
        byte[] raw;
        try { raw = Convert.FromBase64String(image); }
        catch (FormatException) { throw Invalid(); }
        if (raw.Length > ThumbnailImage.MaxDesktopJpegBytes) throw Invalid();
        // Normalize untrusted images using the existing bounded in-process raster decoder.
        using var stream = new MemoryStream(raw, writable: false);
        return (ThumbnailImage.Cover(stream, false, CancellationToken.None, ThumbnailProfile.Desktop), duration);
    }
}
