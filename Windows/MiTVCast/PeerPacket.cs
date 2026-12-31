using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MiTVCast;

// The installation owns one P-256 identity. Only Export() is stored, inside the
// current user's DPAPI-protected file. The wire contains the public point only.
internal sealed class PeerIdentity : IDisposable
{
    private readonly ECDsa signer;
    private readonly byte[] point;
    public string Id { get; }
    public string ShortId => Id.Substring(0, 8).ToUpperInvariant();

    private PeerIdentity(ECDsa key)
    {
        signer = key;
        var p = key.ExportParameters(false);
        point = new byte[] { 4 }.Concat(p.Q.X!).Concat(p.Q.Y!).ToArray();
        Id = Fingerprint(point);
    }

    public static PeerIdentity Generate()
    {
#if NETFRAMEWORK
        // Explicitly allow exporting this unnamed, transient key once into the DPAPI store.
        using var key = CngKey.Create(CngAlgorithm.ECDsaP256, null, new CngKeyCreationParameters
        {
            ExportPolicy = CngExportPolicies.AllowPlaintextExport
        });
        return new PeerIdentity(new ECDsaCng(key));
#else
        return new PeerIdentity(ECDsa.Create(ECCurve.NamedCurves.nistP256));
#endif
    }

    private static ECParameters Coordinates(byte[] bytes) => new()
    {
        Curve = ECCurve.NamedCurves.nistP256,
        Q = new ECPoint { X = bytes.Skip(1).Take(32).ToArray(), Y = bytes.Skip(33).Take(32).ToArray() }
    };

    public string Export() => Convert.ToBase64String(point.Concat(signer.ExportParameters(true).D!).ToArray());

    public static PeerIdentity Import(string encoded)
    {
        var bytes = Convert.FromBase64String(encoded);
        if (bytes.Length != 97 || bytes[0] != 4) throw new CryptographicException("电脑身份记录无效。");
        var p = Coordinates(bytes);
        p.D = bytes.Skip(65).ToArray();
        return new PeerIdentity(ECDsa.Create(p));
    }

    internal static string Hex(byte[] data) => BitConverter.ToString(data).Replace("-", "").ToLowerInvariant();
    private static string Fingerprint(byte[] point)
    {
        using var sha = SHA256.Create();
        return Hex(sha.ComputeHash(point).Take(16).ToArray());
    }

    public string Proof(string header) => Convert.ToBase64String(point) + "." +
        Convert.ToBase64String(signer.SignData(Encoding.ASCII.GetBytes(header), HashAlgorithmName.SHA256));

    public static bool Verify(string header, string id, string proof)
    {
        if (proof.Length != 177 || proof[88] != '.') return false;
        try
        {
            var pub = Convert.FromBase64String(proof.Substring(0, 88));
            var signature = Convert.FromBase64String(proof.Substring(89));
            if (pub.Length != 65 || pub[0] != 4 || signature.Length != 64 || Fingerprint(pub) != id ||
                Convert.ToBase64String(pub) + "." + Convert.ToBase64String(signature) != proof) return false;
            using var verifier = ECDsa.Create(Coordinates(pub));
            return verifier.VerifyData(Encoding.ASCII.GetBytes(header), signature, HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException) { return false; }
    }

    public void Dispose() => signer.Dispose();
}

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

    private static string Base64(string value) => Convert.ToBase64String(Utf8.GetBytes(value));
    public static byte[] Create(PeerIdentity sender, string to, string nonce, string op, string name,
        string value, long now)
    {
        string header = string.Join("|", "MC2", sender.Id, to, now.ToString(CultureInfo.InvariantCulture),
            nonce, op, Base64(name), Base64(value));
        return Encoding.ASCII.GetBytes(header + "|" + sender.Proof(header));
    }

    private static bool Decode(string encoded, int limit, out string value)
    {
        value = "";
        try
        {
            var data = Convert.FromBase64String(encoded);
            if (data.Length > limit || Convert.ToBase64String(data) != encoded) return false;
            value = Utf8.GetString(data);
            return !value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) is
                UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);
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
    private readonly Dictionary<string, (long expires, byte[]? reply)> recent = new();
    internal bool Reserve(PeerPacket request, long now, out byte[]? reply)
    {
        reply = null;
        string key = request.From + request.Nonce;
        foreach (var old in recent.Where(r => r.Value.expires <= now).Select(r => r.Key).ToArray())
            recent.Remove(old);
        if (recent.TryGetValue(key, out var previous)) { reply = previous.reply; return false; }
        if (recent.Count >= 512) return false;
        recent[key] = (now + 250, null);
        return true;
    }

    internal void Complete(PeerPacket request, byte[] reply)
    {
        string key = request.From + request.Nonce;
        if (recent.TryGetValue(key, out var entry)) recent[key] = (entry.expires, reply);
    }
}
