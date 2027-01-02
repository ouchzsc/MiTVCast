using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;

namespace MiTVCast;

// An explicit refresh hides only confirmed failures. No result changes the subscription.
internal static class OnlineAvailability
{
    private const int ManifestLimit = 64 * 1024;
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        UseCookies = false, UseDefaultCredentials = false, UseProxy = false, AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    });

    internal static Task<bool> IsUnavailableAsync(Uri url, CancellationToken token) =>
        CheckAsync(url, token, false, 5000);

    // The in-process test server and every link it returns must stay on loopback.
    internal static Task<bool> CheckLoopbackAsync(Uri url, CancellationToken token, int timeoutMs = 5000) =>
        CheckAsync(url, token, true, timeoutMs);

    private static async Task<bool> CheckAsync(Uri url, CancellationToken token, bool loopback, int timeoutMs)
    {
        token.ThrowIfCancellationRequested();
        if (!OnlinePlayerDecoder.Accepts(url)) return true;
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
        timer.CancelAfter(timeoutMs);
        try
        {
            bool manifest = url.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
            var dead = await Inspect(url, manifest, 0, loopback, timer.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return dead;
        }
        catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        // DNS, TLS, a timeout or an inconclusive response cannot establish a dead link.
        catch (Exception e) when (timer.IsCancellationRequested || e is HttpRequestException or IOException or
            OperationCanceledException or WebException or System.Net.Sockets.SocketException or
            ArgumentException or InvalidOperationException or FormatException or InvalidDataException or
            NotSupportedException or System.Security.SecurityException or TimeoutException) { return false; }
    }

    internal static Uri? Redirect(Uri basis, string location)
    {
        var next = OnlineFeed.Link(basis, location);
        return next == null || (basis.Scheme == "https" && next.Scheme != "https") ? null : next;
    }

    internal static Task<bool> IsPublicAsync(Uri link, CancellationToken token) => Permitted(link, false, token);

    private static async Task<bool> Permitted(Uri link, bool loopback, CancellationToken token)
    {
        // Do not turn a downloaded playlist into background LAN requests.
        if (loopback) return IPAddress.TryParse(link.DnsSafeHost, out var ip) && IPAddress.IsLoopback(ip);
        if (OnlineFeed.LocalHost(link)) return false;
        if (link.HostNameType != UriHostNameType.Dns) return true;
        var resolve = Dns.GetHostAddressesAsync(link.DnsSafeHost);
        var aborted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => aborted.TrySetResult(true));
        if (await Task.WhenAny(resolve, aborted.Task).ConfigureAwait(false) != resolve)
            throw new OperationCanceledException(token);
        var addresses = await resolve.ConfigureAwait(false);
        return addresses.Length != 0 && !addresses.Any(OnlineFeed.LocalAddress);
    }

    private static async Task<bool> Inspect(Uri url, bool manifest, int depth, bool loopback, CancellationToken token)
    {
        var origin = url;
        bool head = !manifest;
        int redirects = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!await Permitted(url, loopback, token).ConfigureAwait(false)) return false;
            using var request = new HttpRequestMessage(head ? HttpMethod.Head : HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("MiTVCast/1.0");
            request.Headers.ConnectionClose = true;
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308)
            {
                var next = Redirect(url, response.Headers.Location?.OriginalString ?? "");
                if (next == null || ++redirects > 3) return true;
                url = next;
                continue;
            }

            string type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
            bool playlist = type.Contains("mpegurl");
            bool unsupported = type is "text/html" or "application/xhtml+xml" or "application/json" or
                "application/dash+xml" or "video/x-flv" or "video/x-matroska" or "video/webm";
            // Many working CDN endpoints deny HEAD or return their landing page.
            // Confirm with GET, stopping at the headers unless this is an HLS playlist.
            if (head && (status is 401 or 403 or 404 or 405 or 410 or 501 ||
                response.IsSuccessStatusCode && (unsupported || playlist && depth == 0)))
            {
                head = false;
                manifest = playlist && depth == 0;
                // HEAD can follow a different path (for example to a login page).
                url = origin;
                redirects = 0;
                continue;
            }
            if (status is 401 or 403 or 404 or 410) return true;
            if (!response.IsSuccessStatusCode) return false;
            if (unsupported) return true;
            if (!manifest || head || !playlist && (type.StartsWith("video/", StringComparison.Ordinal) ||
                type.StartsWith("audio/", StringComparison.Ordinal)))
                return false;
            return await InspectPlaylist(url, response, depth, loopback, token).ConfigureAwait(false);
        }
    }

    private static async Task<bool> InspectPlaylist(Uri basis, HttpResponseMessage response, int depth,
        bool loopback, CancellationToken token)
    {
        // Only read a bounded prefix. No keys or artwork. If the first choice
        // fails, allow one alternative rendition or newer live segment.
        using var abort = token.Register(response.Dispose);
        using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        var buffer = new byte[ManifestLimit];
        int used = 0;
        while (used < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer, used, buffer.Length - used, token).ConfigureAwait(false);
            if (n == 0) break;
            used += n;
        }
        token.ThrowIfCancellationRequested();
        string text = Encoding.UTF8.GetString(buffer, 0, used).TrimStart('\uFEFF').TrimStart();
        if (!text.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase)) return text.Length > 0;
        if (used == ManifestLimit) text = text.Substring(0, Math.Max(0, text.LastIndexOf('\n')));
        using var lines = new StringReader(text);
        bool variant = false;
        string? first = null, latest = null;
        while (lines.ReadLine() is string raw)
        {
            string line = raw.Trim();
            if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase)) variant = true;
            if (line.Length == 0 || line[0] == '#') continue;
            first ??= line;
            latest = line;
        }
        if (first == null || variant && depth >= 1) return false;
        var next = OnlineFeed.Link(basis, first);
        if (next == null) return true;
        if (!await Inspect(next, variant, depth + 1, loopback, token).ConfigureAwait(false)) return false;
        // The oldest segment of a sliding live playlist may already have expired.
        if (latest == first || text.IndexOf("#EXT-X-ENDLIST", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        var recent = OnlineFeed.Link(basis, latest!);
        return recent == null || await Inspect(recent, variant, depth + 1, loopback, token).ConfigureAwait(false);
    }
}
