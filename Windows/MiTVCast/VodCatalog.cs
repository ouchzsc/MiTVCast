using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MiTVCast;

// Match a subscription already saved on the TV without sending the provider's API URL.
internal sealed class VodSite
{
    internal Uri Url { get; }
    internal string Name { get; }
    internal string Source { get; }

    internal VodSite(OnlineSubscription subscription)
    {
        if (!VodShare.Eligible(subscription)) throw new InvalidDataException();
        Url = subscription.Url;
        Name = VodCatalog.Label(subscription.Name, "影视订阅", 160);
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(Url.AbsoluteUri));
        Source = BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
    }
}

// One catalog per connection. A request can only name an offered source or a random
// key from its last listing. Neither URLs nor provider IDs come from the TV.
internal sealed class VodCatalog
{
    private readonly IReadOnlyList<VodSite> sites;
    private readonly Func<Uri, CancellationToken, Task<IReadOnlyList<OnlineEntry>>> load;
    private readonly Dictionary<string, Dictionary<string, string>> details = new();

    internal VodCatalog(IReadOnlyList<VodSite> sites,
        Func<Uri, CancellationToken, Task<IReadOnlyList<OnlineEntry>>>? load = null)
    {
        this.sites = sites;
        this.load = load ?? ((uri, token) => OnlineFeed.LoadAsync(uri, false, token, forVodShare: true));
    }

    internal static bool IsApi(Uri uri)
    {
        if (!SafeAddress(uri)) return false;
        const string path = "/api.php/provide/vod";
        return uri.AbsolutePath.EndsWith(path, StringComparison.OrdinalIgnoreCase) ||
            uri.AbsolutePath.EndsWith(path + "/", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool SafeAddress(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != "https" || OnlineFeed.ValidUrl(uri.OriginalString) == null ||
            OnlineFeed.LocalHost(uri) || !OnlineCast.DirectAddress(uri) || uri.Host.EndsWith(".", StringComparison.Ordinal))
            return false;
        foreach (string part in uri.Query.TrimStart('?').Split('&', ';'))
        {
            string key = Uri.UnescapeDataString(part.Split('=')[0]).ToLowerInvariant();
            if (key is "access_token" or "api_key" or "apikey" or "authorization") return false;
        }
        return true;
    }

    internal static string Label(string text, string fallback, int limit = 320)
    {
        string value = text.Trim();
        if (value.Length == 0 || value.Contains("://") || value.Contains("?") || value.Any(char.IsControl) ||
            value.StartsWith("//", StringComparison.Ordinal) || value.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            return fallback;
        return value.Length <= limit ? value : value.Substring(0, char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit);
    }

    internal async Task<IReadOnlyList<byte[]>> PageAsync(string source, string id, string requestId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var site = sites.FirstOrDefault(s => s.Source == source);
            if (site == null) return Encode(Array.Empty<object>(), requestId);
            bool listing = id.Length == 0;
            Uri url = site.Url;
            if (listing) details.Remove(source);
            else
            {
                if (!details.TryGetValue(source, out var current) || !current.TryGetValue(id, out var detail))
                    return Encode(Array.Empty<object>(), requestId);
                url = OnlineFeed.SiteDetail(site.Url, detail) ?? throw new InvalidDataException();
            }
            var page = await load(url, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var rows = new List<object>();
            var next = new Dictionary<string, string>();
            foreach (var item in page)
            {
                var title = Label(item.Title, "在线视频");
                var group = Label(item.Group, "");
                var link = item.Url;
                if (listing)
                {
                    // A provider may redirect its listing (for example to add a trailing slash).
                    // Retain only its parsed record ID. Always query the original authorized API.
                    if (!item.IsFolder || item.IsSite || item.IsPage || !IsApi(link) ||
                        OnlineFeed.Parameter(link, "ids") is not { Length: > 0 and <= 128 } detail)
                        continue;
                    string key = Guid.NewGuid().ToString("D");
                    next[key] = detail;
                    rows.Add(new { title, group, id = key });
                }
                else
                {
                    if (!item.IsEpisode || !SafeAddress(link) ||
                        !(link.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
                          link.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))) continue;
                    rows.Add(new { title, group, url = link.AbsoluteUri });
                }
                if (rows.Count == 500) break;
            }
            var chunks = Encode(rows, requestId);
            if (listing) details[source] = next;
            return chunks;
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            // No diagnostics or provider parameters on the wire.
            return Encode(Array.Empty<object>(), requestId);
        }
    }

    private static IReadOnlyList<byte[]> Encode(IReadOnlyList<object> rows, string requestId)
    {
        // Validate the entire response before transmitting any of its frames.
        var result = new List<byte[]>();
        int remaining = 2 * 1024 * 1024;
        for (int offset = 0; offset < Math.Max(rows.Count, 1); offset += 8)
        {
            var frame = ReceiverSocket.Encode(new
            {
                op = "vodPage", requestId, offset, total = rows.Count, rows = rows.Skip(offset).Take(8).ToArray()
            });
            if (frame.Length > 65536 || (remaining -= frame.Length) < 0) throw new InvalidDataException();
            result.Add(frame);
        }
        return result;
    }
}
