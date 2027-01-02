using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MiTVCast;

// Use the saved subscription URL as a stable key for favorites and viewing progress.
internal sealed class VodSite
{
    internal Uri Url { get; }
    internal string Name { get; }
    internal string Source { get; }

    internal VodSite(OnlineSubscription subscription)
    {
        if (!Eligible(subscription)) throw new InvalidDataException();
        Url = subscription.Url;
        Name = Label(subscription.Name, "影视订阅", 160);
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(Url.AbsoluteUri));
        Source = BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
    }

    internal static bool Eligible(OnlineSubscription subscription) =>
        subscription.Playlist == null && IsApi(subscription.Url);

    internal static bool IsApi(Uri uri)
    {
        if (!SafeAddress(uri)) return false;
        const string path = "/api.php/provide/vod";
        return uri.AbsolutePath.EndsWith(path, StringComparison.OrdinalIgnoreCase) ||
            uri.AbsolutePath.EndsWith(path + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool SafeAddress(Uri uri)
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
}
