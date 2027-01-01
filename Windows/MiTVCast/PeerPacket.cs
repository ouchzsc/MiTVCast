using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace MiTVCast;

// MC2 accepts no filenames, URLs, command lines or remote file data.
internal sealed class PeerPacket
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal const int MaxLength = 1200;
    internal static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public string From { get; }
    public string To { get; }
    public string Nonce { get; }
    public string Op { get; }
    public string Name { get; }
    public string Value { get; }

    private PeerPacket(string[] fields, string name, string value)
    {
        From = fields[1];
        To = fields[2];
        Nonce = fields[4];
        Op = fields[5];
        Name = name;
        Value = value;
    }

    internal static bool ValidHex(string s, int size = 32) => s.Length == size &&
        s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static string RandomHex()
    {
        var bytes = new byte[16];
        using var random = RandomNumberGenerator.Create();
        random.GetBytes(bytes);
        return PeerIdentity.Hex(bytes);
    }

    // Only opaque item IDs travel in requests. The source also checks that
    // a cast address names a TV it has discovered on its own network.
    internal static bool ValidLibraryRequest(string value)
    {
        if (value.Length > 64 || value.Any(c => c > 127)) return false;
        string[] fields = value.Split(',');
        if (fields.Length is not (2 or 3)) return false;
        if (fields[1] == "-")
        {
            if (fields[0] != "list") return false;
        }
        else if (fields[1].Length != 36 || !Guid.TryParseExact(fields[1], "D", out Guid id) || id == Guid.Empty ||
                 !id.ToString("D").Equals(fields[1], StringComparison.OrdinalIgnoreCase)) return false;
        switch (fields[0])
        {
            case "art" or "backdrop" or "open" or "close" or "state" or "pause" or "resume" or "stop":
                return fields.Length == 2;
            case "list" or "seek":
                if (fields.Length != 3 || !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out int n)
                    || n.ToString(CultureInfo.InvariantCulture) != fields[2]) return false;
                return fields[0] == "list" ? n <= 10_000_000 && n % 32 == 0 : n <= 8_640_000;
            case "cast":
                if (fields.Length != 3 || !IPAddress.TryParse(fields[2], out var address) ||
                    address.ToString() != fields[2]) return false;
                var ip = address.GetAddressBytes();
                return ip.Length == 4 && (ip[0] == 10 || ip[0] == 172 && ip[1] is >= 16 and <= 31 ||
                    ip[0] == 192 && ip[1] == 168);
            default: return false;
        }
    }

    // These requests only affect transient, in-memory library state.
    internal bool TransientLibraryRequest => Op == "lib1" &&
        Value.Split(',')[0] is "list" or "art" or "backdrop" or "open" or "close" or "state";

    private static string Base64(string value) => Convert.ToBase64String(Utf8.GetBytes(value));
    public static byte[] Create(PeerIdentity sender, string to, string nonce, string op, string name,
        string value, long now)
    {
        string header = string.Join("|", "MC2", sender.Id, to, now.ToString(CultureInfo.InvariantCulture),
            nonce, op, Base64(name), Base64(value));
        return Encoding.ASCII.GetBytes(header + "|" + sender.Proof(header));
    }

    internal static bool SafeText(string value) => !value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) is
        UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);

    private static bool Decode(string encoded, int limit, out string value)
    {
        value = "";
        try
        {
            var data = Convert.FromBase64String(encoded);
            if (data.Length > limit || Convert.ToBase64String(data) != encoded) return false;
            value = Utf8.GetString(data);
            return SafeText(value);
        }
        catch (FormatException) { return false; }
        catch (DecoderFallbackException) { return false; }
    }

    public static PeerPacket? Parse(byte[] data, string receiver, long now)
    {
        if (data.Length is < 1 or > MaxLength || data.Any(c => c is < 33 or > 126)) return null;
        var f = Encoding.ASCII.GetString(data).Split('|');
        if (f.Length != 9 || f[0] != "MC2" || !ValidHex(f[1]) || f[1] == receiver ||
            f[2] != (f[5] == "find" ? "*" : receiver) || !ValidHex(f[4]) ||
            !long.TryParse(f[3], NumberStyles.None, CultureInfo.InvariantCulture, out var time) ||
            time < now - 120 || time > now + 120 || time.ToString(CultureInfo.InvariantCulture) != f[3] ||
            !Decode(f[6], 96, out string name) || string.IsNullOrWhiteSpace(name) ||
            !Decode(f[7], 480, out string value)) return null;
        bool valid = f[5] switch
        {
            "find" or "status" or "show" or "play" or "pause" or "resume" or "stop" or "check" or "update" or "desk1" => value == "",
            "lanup1" => LanRelease.Parse(value) != null,
            "lib1" => ValidLibraryRequest(value),
            "here" => value is "Mac,0" or "Mac,1" or "Mac,2" or "Windows,0" or "Windows,1" or "Windows,2",
            "ok" or "err" => true,
            _ => false
        };
        if (!valid || !PeerIdentity.Verify(string.Join("|", f.Take(8)), f[1], f[8])) return null;
        return new PeerPacket(f, name, value);
    }
}

// Reserve before starting an async operation. Duplicates may retrieve its result but never re-run it.
internal sealed class PeerHistory
{
    private readonly Dictionary<string, (long expires, bool transient, byte[]? reply)> recent = new();
    internal bool Reserve(PeerPacket request, long now, out byte[]? reply)
    {
        reply = null;
        string key = request.From + request.Nonce;
        foreach (var old in recent.Where(r => r.Value.expires <= now).Select(r => r.Key).ToArray())
            recent.Remove(old);
        if (recent.TryGetValue(key, out var previous)) { reply = previous.reply; return false; }
        // A page of previews should not consume the ordinary command quota.
        bool transient = request.TransientLibraryRequest;
        if (recent.Values.Count(item => item.transient == transient) >= (transient ? 4096 : 512)) return false;
        recent[key] = (now + 250, transient, null);
        return true;
    }

    internal void Complete(PeerPacket request, byte[] reply)
    {
        string key = request.From + request.Nonce;
        if (recent.TryGetValue(key, out var entry)) recent[key] = (entry.expires, entry.transient, reply);
    }

    internal void ForgetReplies(string id)
    {
        foreach (var key in recent.Keys.Where(k => k.StartsWith(id, StringComparison.Ordinal)).ToArray())
        {
            var entry = recent[key];
            recent[key] = (entry.expires, entry.transient, null);
        }
    }
}
