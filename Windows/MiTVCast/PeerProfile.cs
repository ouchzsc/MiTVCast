using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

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

    internal static bool ValidId(string id) => id.Length == 32 &&
        id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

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

internal sealed class PeerLimit
{
    public string Name { get; set; } = "";
    public string Platform { get; set; } = "";
    public bool AllowControl { get; set; }
}

internal sealed class PeerSettings
{
    public int Format { get; set; } = 2;
    public string Identity { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public Dictionary<string, PeerLimit> Limits { get; set; } = new();
    public Dictionary<string, long> Nonces { get; set; } = new();

    private bool createOnly;

    public static PeerSettings Read(string file, bool requireExisting = false)
    {
        byte[] encrypted;
        try
        {
            if ((File.GetAttributes(file) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new IOException("互控配置文件路径无效。");
            encrypted = File.ReadAllBytes(file);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (requireExisting) throw new IOException("未找到升级前的设备身份，已停止升级。", ex);
            return new PeerSettings { createOnly = true };
        }
        var raw = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
        var result = Decode(Encoding.UTF8.GetString(raw));
        if (requireExisting && result.Identity.Length == 0)
            throw new IOException("互控配置版本不匹配，已停止升级。");
        return result;
    }

    internal static PeerSettings Decode(string json)
    {
        var parser = new JavaScriptSerializer();
        if (parser.DeserializeObject(json) is not Dictionary<string, object> fields ||
            !fields.TryGetValue("Enabled", out var power) || power is not bool enabled)
            throw new InvalidDataException("互控设置无效。");
        // MC1 identities were random. Never transfer their authorizations to a new signing identity.
        if (!fields.ContainsKey("Format") && fields.ContainsKey("Trust")) return new PeerSettings { Enabled = enabled };
        var settings = parser.Deserialize<PeerSettings>(json);
        if (!fields.ContainsKey("Format") || !fields.ContainsKey("Limits") || !fields.ContainsKey("Nonces") ||
            settings == null || settings.Format != 2 || string.IsNullOrEmpty(settings.Identity) ||
            settings.Limits == null || settings.Nonces == null ||
            settings.Limits.Count > 64 || settings.Limits.Any(kv => !PeerIdentity.ValidId(kv.Key) || kv.Value == null) ||
            settings.Nonces.Count > 512) throw new InvalidDataException("互控设置无效。");
        return settings;
    }

    public void Save(string file)
    {
        var raw = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(this));
        var encrypted = ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, encrypted);
            // Never overwrite another process that won the first-run race.
            // An existing profile must not be silently recreated after deletion.
            if (createOnly) File.Move(temp, file);
            else File.Replace(temp, file, null);
            createOnly = false;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
