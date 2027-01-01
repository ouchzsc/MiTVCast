using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MiTVCast;

// MC2 authenticates the sender and this particular offer. A separate, pinned
// release key authorizes the version, exact length and SHA-256 of the full ZIP.
internal sealed class LanRelease
{
    private const string ReleaseKey = "BE6SgtjZ18Sw3qzsvnZBT1RmXySqDsNnqj0qBjP3tqqUcss7wPacsBqeaudYD0l3Dk6z0C9NZLG2PqYGPserOTg=";
    internal const int MaxBytes = 128 * 1024 * 1024;
    internal readonly int Port, Size;
    internal readonly Guid Token;
    internal readonly string Number, Digest;
    private readonly byte[] signature;

    private LanRelease(int port, Guid token, string number, int size, string digest, byte[] signature)
    {
        Port = port;
        Token = token;
        Number = number;
        Size = size;
        Digest = digest;
        this.signature = signature;
    }

    // Canonical wire syntax only. Do not contact the sender until IsTrusted
    // and IsNewerThan have both succeeded.
    internal static LanRelease? Parse(string text)
    {
        static bool Decimal(string s, int max, out int result) =>
            int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out result) &&
            result >= 0 && result <= max && result.ToString(CultureInfo.InvariantCulture) == s;
        var f = text.Split(',');
        if (f.Length != 6 || !Decimal(f[0], 65535, out int port) || port < 49152 ||
            !Guid.TryParseExact(f[1], "D", out var token) || token == Guid.Empty ||
            token.ToString("D").ToUpperInvariant() != f[1] ||
            !Decimal(f[3], MaxBytes, out int size) || size == 0 ||
            f[4].Length != 64 || f[4].Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            f[5].Length != 88) return null;
        var parts = f[2].Split('.');
        if (parts.Length != 3 || !parts.All(p => Decimal(p, ushort.MaxValue, out _))) return null;
        try
        {
            byte[] signature = Convert.FromBase64String(f[5]);
            return signature.Length == 64 && Convert.ToBase64String(signature) == f[5]
                ? new LanRelease(port, token, f[2], size, f[4], signature) : null;
        }
        catch (FormatException) { return null; }
    }

    internal bool IsNewerThan(Version current) =>
        new Version(Number) > new Version(current.Major, current.Minor, Math.Max(0, current.Build));

    internal bool IsTrusted => VerifyWith(ReleaseKey);

    // A test can check a separate key, but cannot turn that result into a
    // trusted release. Installation always consults the embedded key above.
    internal bool VerifyWith(string publicKey)
    {
        try
        {
            byte[] point = Convert.FromBase64String(publicKey);
            if (point.Length != 65 || point[0] != 4) return false;
            using var verifier = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = point.Skip(1).Take(32).ToArray(), Y = point.Skip(33).ToArray() }
            });
            string message = FormattableString.Invariant($"MiTVCast-Windows-FFmpeg-v1|{Number}|{Size}|{Digest}");
            return verifier.VerifyData(Encoding.ASCII.GetBytes(message), signature, HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            return false;
        }
    }
}
