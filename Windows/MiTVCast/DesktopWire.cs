using System.IO;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace MiTVCast;

// An offer is for one short-lived connection. MC2 signs the DER digest of
// the certificate. The client signs a fresh challenge inside that TLS tunnel.
internal sealed class DesktopWire : IDisposable
{
    internal const int Port = 18769;
    private readonly X509Certificate2 certificate;
    private readonly string fingerprint;
    private readonly SemaphoreSlim writer = new(1, 1);
    internal string Offer => "MCD1:" + fingerprint;

    public DesktopWire()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=MiTVCast", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        var now = DateTimeOffset.UtcNow;
        using var issued = request.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(12));
        // Schannel on .NET Framework needs a key container. A non-persistent
        // import removes that container on disposal. Never install a trust root.
        var password = PeerPacket.RandomHex();
        var pfx = issued.Export(X509ContentType.Pfx, password);
        try { certificate = new X509Certificate2(pfx, password, X509KeyStorageFlags.UserKeySet); }
        finally { Array.Clear(pfx, 0, pfx.Length); }
        using var sha = SHA256.Create();
        fingerprint = PeerIdentity.Hex(sha.ComputeHash(certificate.RawData));
    }

    internal static (int width, int height, int fps) Verify(byte[] answer, string id, string hash, string challenge)
    {
        if (answer.Length != 178 || answer[0] > 2 || !PeerPacket.ValidHex(hash, 64) || !PeerPacket.ValidHex(challenge) ||
            !PeerIdentity.Verify($"MCD1|{hash}|{challenge}|{(char)('0' + answer[0])}", id, Encoding.ASCII.GetString(answer, 1, 177)))
            throw new AuthenticationException("桌面身份核验失败。");
        return answer[0] switch { 0 => (1280, 720, 30), 1 => (1920, 1080, 30), _ => (1920, 1080, 60) };
    }

    internal async Task<(int width, int height, int fps)> AuthenticateAsync(SslStream stream, string id, CancellationToken token)
    {
        await stream.AuthenticateAsServerAsync(certificate, false, SslProtocols.Tls12, false).ConfigureAwait(false);
        var challenge = PeerPacket.RandomHex();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(challenge), 0, 32, token).ConfigureAwait(false);
        var answer = new byte[178];
        await ReadAsync(stream, answer, token).ConfigureAwait(false);
        return Verify(answer, id, fingerprint, challenge);
    }

    internal static async Task ReadAsync(Stream stream, byte[] buffer, CancellationToken token)
    {
        for (int offset = 0; offset < buffer.Length;)
        {
            token.ThrowIfCancellationRequested();
            int n = await stream.ReadAsync(buffer, offset, buffer.Length - offset, token).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException();
            offset += n;
        }
    }

    internal static Task SizeAsync(Stream stream, int width, int height, CancellationToken token) =>
        stream.WriteAsync(new[] { (byte)(width >> 8), (byte)width, (byte)(height >> 8), (byte)height }, 0, 4, token);

    internal Task FrameAsync(Stream stream, byte[] frame, CancellationToken token)
    {
        if (frame.Length is < 5 or > 8388608) throw new InvalidDataException("视频帧长度无效。");
        int n = frame.Length;
        return WriteAsync(stream, new[] { (byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n }, frame, token);
    }

    internal Task PongAsync(Stream stream, byte[] packet, CancellationToken token) =>
        WriteAsync(stream, new byte[4], packet.Skip(1).ToArray(), token);

    private async Task WriteAsync(Stream stream, byte[] header, byte[] body, CancellationToken token)
    {
        await writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(header, 0, header.Length, token).ConfigureAwait(false);
            await stream.WriteAsync(body, 0, body.Length, token).ConfigureAwait(false);
        }
        finally { writer.Release(); }
    }

    public void Dispose() => certificate.Dispose();
}
