using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Web.Script.Serialization;
using Fields = System.Collections.Generic.Dictionary<string, object>;

namespace MiTVCast;

internal sealed class OnlineEntry
{
    public string Title { get; }
    public string Group { get; }
    public Uri Url { get; }
    public bool IsFolder { get; }
    public bool IsSite { get; }
    public bool IsHls { get; }

    internal OnlineEntry(string title, string group, Uri url, bool isFolder = false, bool isSite = false,
        bool isHls = false)
    {
        Title = title;
        Group = group;
        Url = url;
        IsFolder = isFolder;
        IsSite = isSite;
        IsHls = !isFolder && !isSite && (isHls || url.IsAbsoluteUri &&
            url.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase));
    }
}

// User-initiated requests only. Resolving a playlist never preloads its sites, artwork,
// streams or scripts. A TVBox site or detail is another explicit navigation.
internal static class OnlineFeed
{
    internal const int MaxBytes = 4 * 1024 * 1024;
    private const int MaxItems = 10000;
    private const int MaxUrl = 4096;
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        UseCookies = false, UseDefaultCredentials = false, UseProxy = false, AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    });

    private static bool SafeText(string value) => value.Length is > 0 and <= MaxUrl &&
        !value.Any(c => char.IsControl(c) || c is '\\' or '"' or '|' or '#') &&
        value.IndexOf("%0d", StringComparison.OrdinalIgnoreCase) < 0 &&
        value.IndexOf("%0a", StringComparison.OrdinalIgnoreCase) < 0;

    internal static Uri? ValidUrl(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !SafeText(value)) return null;
        value = value.Trim();
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") ||
            url.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            url.Port <= 0 || url.UserInfo.Length > 0 || url.AbsoluteUri.Length > MaxUrl) return null;
        return url;
    }

    // Local sources can be entered explicitly. Reject obvious cases where an online
    // configuration points a client at localhost, local names or private IP literals.
    internal static bool LocalHost(Uri url)
    {
        if (url.IsLoopback) return true;
        string host = url.DnsSafeHost.TrimEnd('.');
        if (!IPAddress.TryParse(host, out var ip))
            return !host.Contains('.') || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase);
        return LocalAddress(ip);
    }

    internal static bool LocalAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        byte[] b = ip.GetAddressBytes();
        if (b.Length == 16)
            return IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.IPv6Any) || ip.IsIPv6LinkLocal ||
                ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || (b[0] & 254) == 252;
        return b[0] is 0 or 10 or 127 or >= 224 || b[0] == 169 && b[1] == 254 ||
            b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168 ||
            b[0] == 100 && b[1] is >= 64 and <= 127;
    }

    internal static Uri? Link(Uri basis, string address)
    {
        if (!SafeText(address) || !Uri.TryCreate(basis, address, out var result)) return null;
        var target = ValidUrl(result.AbsoluteUri);
        if (target == null || target.Host != basis.Host && LocalHost(target) && !LocalHost(basis)) return null;
        return target;
    }

    private static bool Ends(Uri url, string ext) => url.AbsolutePath.EndsWith(ext, StringComparison.OrdinalIgnoreCase);
    private static bool Direct(Uri url) => Ends(url, ".mp4") || Ends(url, ".m3u8");
    private static InvalidDataException TooLarge() => new("订阅过大，请使用不超过 4 MB、1 万条内容的列表。");

    internal static async Task<IReadOnlyList<OnlineEntry>> LoadAsync(Uri url, bool live, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!url.IsAbsoluteUri || ValidUrl(url.OriginalString) == null)
            throw new InvalidDataException("请输入有效的 HTTP 或 HTTPS 地址。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            return await FetchAsync(url, live, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (Exception) when (timeout.IsCancellationRequested) { throw new InvalidDataException("读取订阅超时，请重试。"); }
        catch (InvalidDataException) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or WebException)
        {
            // Framework errors can include the user's complete signed URL.
            throw new InvalidDataException("无法连接订阅，请检查地址和网络后重试。");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException or OverflowException)
        {
            throw new InvalidDataException("订阅格式有误，请检查内容或更换地址。");
        }
    }

    private static async Task<IReadOnlyList<OnlineEntry>> FetchAsync(Uri url, bool live, CancellationToken token)
    {
        for (int redirects = 0; ; redirects++)
        {
            if (Ends(url, ".mp4")) return Single(url, live);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("MiTVCast/1.0");
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                var next = Link(url, response.Headers.Location?.OriginalString ?? "");
                if (next == null || redirects >= 3 || url.Scheme == "https" && next.Scheme != url.Scheme)
                    throw new InvalidDataException("订阅跳转无效，请使用最终地址。");
                url = next;
                continue;
            }
            if (response.StatusCode != HttpStatusCode.OK)
                throw new InvalidDataException($"订阅返回 HTTP {(int)response.StatusCode}，请检查地址或稍后重试。");
            var headers = response.Content.Headers;
            if (string.Equals(headers.ContentType?.MediaType, "video/mp4", StringComparison.OrdinalIgnoreCase))
                return Single(url, live);
            if (headers.ContentLength > MaxBytes) throw TooLarge();
            using var abort = token.Register(response.Dispose);
            using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var block = new byte[16384];
            int count;
            while ((count = await stream.ReadAsync(block, 0, block.Length, token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + count > MaxBytes) throw TooLarge();
                buffer.Write(block, 0, count);
            }
            token.ThrowIfCancellationRequested();
            var body = new UTF8Encoding(false, true).GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            return Parse(url, body, live, token);
        }
    }

    private static string Label(string text)
    {
        if (text.Length > 120) text = text.Substring(0, char.IsHighSurrogate(text[119]) ? 119 : 120);
        return new string(text.Where(c => !char.IsControl(c) && c is not (>= '\u202a' and <= '\u202e')).ToArray()).Trim();
    }

    private static string Fallback(Uri url, bool live)
    {
        var name = Label(Uri.UnescapeDataString(url.Segments.LastOrDefault() ?? "").TrimEnd('/'));
        // An encoded URL or path parameter can contain a signed link. Don't reuse it as a TV title.
        if (name.Length == 0 || name.Any(c => c is '/' or '\\' or '?' or '#' or '@' or ';' or '=') ||
            name.Equals("index.m3u8", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("master.m3u8", StringComparison.OrdinalIgnoreCase))
            return live ? "直播频道" : "在线视频";
        return name;
    }

    private static OnlineEntry[] Single(Uri url, bool live, bool isHls = false) =>
        new[] { new OnlineEntry(Fallback(url, live), "", url, isHls: isHls) };

    private static IReadOnlyList<OnlineEntry> Parse(Uri url, string body, bool live, CancellationToken token)
    {
        body = body.TrimStart('\uFEFF').Trim();
        if (body.StartsWith("{", StringComparison.Ordinal) && live)
            throw new InvalidDataException("请在「在线影视」中添加点播配置。");
        var entries = body.StartsWith("{", StringComparison.Ordinal)
            ? Catalog(url, body, token) : Playlist(url, body, live, token);
        if (entries.Count == 0)
            throw new InvalidDataException(live ? "没有找到可用频道，请检查 M3U 订阅。" :
                "没有找到可用片源，请使用 MP4、M3U8、M3U 或能直接播放的 Type 1 接口。");
        return entries;
    }

    // The first comma outside quotes separates EXTINF attributes from the display name.
    private static (string title, string group) Info(string line)
    {
        string title = "", group = "";
        int i = 8;
        while (i < line.Length)
        {
            if (line[i] == ',')
            {
                string name = line.Substring(i + 1).Trim();
                if (name.Length > 0) title = name;
                break;
            }
            if (char.IsWhiteSpace(line[i])) { i++; continue; }
            int start = i;
            while (i < line.Length && !char.IsWhiteSpace(line[i]) && line[i] != ',' && line[i] != '=') i++;
            string key = line.Substring(start, i - start);
            while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
            if (i == line.Length || line[i] != '=') continue;
            i++;
            while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
            char quote = i < line.Length && line[i] is '"' or '\'' ? line[i++] : '\0';
            start = i;
            while (i < line.Length && (quote != '\0' ? line[i] != quote :
                       line[i] != ',' && !char.IsWhiteSpace(line[i]))) i++;
            string value = line.Substring(start, i - start);
            if (quote != '\0' && i < line.Length) i++;
            if (key.Equals("group-title", StringComparison.OrdinalIgnoreCase)) group = value;
            if (key.Equals("tvg-name", StringComparison.OrdinalIgnoreCase)) title = value;
        }
        return (Label(title), Label(group));
    }

    internal static IReadOnlyList<OnlineEntry> Imported(string playlist, bool live, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (playlist.Length > MaxBytes || Encoding.UTF8.GetByteCount(playlist) > MaxBytes) throw TooLarge();
        string text = playlist.TrimStart('\uFEFF').Trim();
        if (text.Length == 0 || text[0] is '{' or '[' or '<' || text.IndexOf('\0') >= 0)
            throw new InvalidDataException("请选择 UTF-8 编码的 M3U 频道列表或片单。");
        var entries = Playlist(null, text, live, token);
        if (entries.Count == 0)
            throw new InvalidDataException("列表中没有可用的公网 HTTP 或 HTTPS 媒体直链。");
        return entries;
    }

    // A local snapshot has no base URL. Never resolve a relative path or treat it
    // as an explicit request to open a LAN address, another list or a provider.
    private static Uri? ImportedLink(string line, bool live)
    {
        var link = ValidUrl(line);
        if (link == null || LocalHost(link)) return null;
        if (Direct(link) || live && Ends(link, ".ts")) return link;
        return live && !Uri.UnescapeDataString(link.Segments.LastOrDefault() ?? "").Contains('.') ? link : null;
    }

    private static IReadOnlyList<OnlineEntry> Playlist(Uri? url, string text, bool live, CancellationToken token)
    {
        using var lines = new StringReader(text);
        var items = new List<OnlineEntry>();
        bool m3u = false;
        string title = "", group = "";
        while (lines.ReadLine() is string raw)
        {
            token.ThrowIfCancellationRequested();
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (url == null && line.StartsWith("#EXT-X-", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("这是 HLS 播放清单，请直接添加它的在线 M3U8 地址。");
            if (url != null && (line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase)))
                return Single(url, live, isHls: true); // Keep HLS metadata even for extensionless manifests.
            if (line.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase)) m3u = true;
            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                m3u = true;
                var info = Info(line);
                title = info.title;
                if (info.group.Length > 0) group = info.group;
            }
            if (line.StartsWith("#EXTGRP:", StringComparison.OrdinalIgnoreCase)) group = Label(line.Substring(8));
            if (line[0] == '#') continue;
            Uri? media = url == null ? ImportedLink(line, live) :
                m3u || (line.Length <= MaxUrl && Uri.TryCreate(line, UriKind.Absolute, out _))
                ? Link(url, line) : null;
            if (media != null && !Ends(media, ".m3u") && (live || Direct(media)))
            {
                if (items.Count >= MaxItems) throw TooLarge();
                items.Add(new OnlineEntry(title.Length == 0 ? Fallback(media, live) : title, group, media));
            }
            title = group = "";
        }
        return items;
    }

    private static string Field(Fields data, string key)
    {
        if (!data.TryGetValue(key, out var value)) return "";
        return value switch
        {
            string s => s.Trim(),
            int or long => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
            _ => ""
        };
    }

    private static Uri? WithQuery(Uri url, string query, params string[] replaced)
    {
        var keep = url.Query.TrimStart('?').Split('&').Where(p => p.Length > 0 &&
            !replaced.Contains(p.Split('=')[0], StringComparer.OrdinalIgnoreCase));
        return ValidUrl(url.GetLeftPart(UriPartial.Path) + "?" + string.Join("&", keep.Concat(new[] { query })));
    }

    internal static Uri? SiteSearch(Uri api, string keyword)
    {
        if (!api.IsAbsoluteUri || ValidUrl(api.OriginalString) == null || string.IsNullOrWhiteSpace(keyword) ||
            keyword.Length > 256 || keyword.Any(char.IsControl)) return null;
        try { return WithQuery(api, "wd=" + Uri.EscapeDataString(keyword.Trim()), "wd", "pg", "ac", "ids"); }
        catch (UriFormatException) { return null; }
    }

    private static IReadOnlyList<OnlineEntry> Catalog(Uri url, string text, CancellationToken token)
    {
        var parser = new JavaScriptSerializer { MaxJsonLength = MaxBytes, RecursionLimit = 16 };
        if (parser.DeserializeObject(text) is not Fields data)
            throw new InvalidDataException("无法读取点播配置。");
        var items = new List<OnlineEntry>();
        void Add(string name, string group, Uri? address, bool folder, bool isSite = false)
        {
            if (address == null || name.Length == 0) return;
            if (items.Count >= MaxItems) throw TooLarge();
            items.Add(new OnlineEntry(Label(name), Label(group), address, folder, isSite));
        }
        if (data.TryGetValue("sites", out var sites) && sites is object[] sourceList)
        {
            foreach (var site in sourceList.OfType<Fields>())
            {
                token.ThrowIfCancellationRequested();
                if (Field(site, "type") != "1") continue;
                var api = Link(url, Field(site, "api"));
                if (api == null || api == url || Ends(api, ".js") || Ends(api, ".jar")) continue;
                string name = Field(site, "name");
                Add(name.Length == 0 ? api.Host : name, "点播源", api, true, isSite: true);
            }
            return items;
        }
        if (!data.TryGetValue("list", out var list) || list is not object[] rows) return items;
        bool detail = url.Query.TrimStart('?').Split('&').Any(p => p.StartsWith("ids=", StringComparison.OrdinalIgnoreCase));
        foreach (var row in rows.OfType<Fields>())
        {
            token.ThrowIfCancellationRequested();
            string name = Label(Field(row, "vod_name"));
            string group = Label(Field(row, "type_name"));
            string id = Field(row, "vod_id"), links = Field(row, "vod_play_url");
            if (name.Length == 0) continue;
            if (links.Length == 0 && !detail && id.Length is > 0 and <= 128)
            {
                var target = WithQuery(url, "ac=detail&ids=" + Uri.EscapeDataString(id), "ac", "ids", "pg", "wd");
                Add(name, group, target, true);
                continue;
            }
            if (links.Length > 512 * 1024) throw new InvalidDataException("单个节目的播放列表过大，请更换点播源。");
            var sources = Field(row, "vod_play_from").Split(new[] { "$$$" }, 128, StringSplitOptions.None);
            int index = 0;
            foreach (string source in links.Split(new[] { "$$$" }, StringSplitOptions.None))
            {
                string category = sources.Length > 1 && index < sources.Length ? Label(sources[index]) : group;
                index++;
                foreach (string part in source.Split('#'))
                {
                    token.ThrowIfCancellationRequested();
                    int split = part.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                        part.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? -1 : part.IndexOf('$');
                    string episode = split > 0 ? Label(part.Substring(0, split)) : "";
                    var address = Link(url, part.Substring(split + 1).Trim());
                    if (address == null || !Direct(address)) continue;
                    Add(episode.Length == 0 || episode == name ? name : name + " · " + episode, category, address, false);
                }
            }
        }
        if (!detail && items.Count > 0 && int.TryParse(Field(data, "page"), out int page) &&
            int.TryParse(Field(data, "pagecount"), out int total) && page > 0 && page < total)
            Add("下一页", "", WithQuery(url, "pg=" + (page + 1).ToString(CultureInfo.InvariantCulture), "pg"), true);
        return items;
    }
}
