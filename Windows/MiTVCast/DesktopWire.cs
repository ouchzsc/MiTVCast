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
    internal const int HeaderSize = 4;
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
        if (answer.Length != 178 || DesktopQuality.FromMode(answer[0]) is not { } quality ||
            !PeerPacket.ValidHex(hash, 64) || !PeerPacket.ValidHex(challenge) ||
            !PeerIdentity.Verify($"MCD1|{hash}|{challenge}|{(char)('0' + answer[0])}", id, Encoding.ASCII.GetString(answer, 1, 177)))
            throw new AuthenticationException("桌面身份核验失败。");
        return quality;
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

    // Only signed automatic sessions carry a canvas, after authentication.
    internal static (int width, int height) ParseCanvas(byte[] packet)
    {
        if (packet is not { Length: 5 } || packet[0] != 5)
            throw new InvalidDataException("桌面画布请求无效。");
        int width = (packet[1] << 8) | packet[2], height = (packet[3] << 8) | packet[4];
        if (!DesktopQuality.ValidCanvas(width, height))
            throw new InvalidDataException("桌面画布尺寸无效。");
        return (width, height);
    }

    internal static async Task<(int width, int height)> ReadCanvasAsync(Stream stream, CancellationToken token)
    {
        var packet = new byte[5];
        await ReadAsync(stream, packet, token).ConfigureAwait(false);
        return ParseCanvas(packet);
    }

    internal static Task SizeAsync(Stream stream, int width, int height, CancellationToken token) =>
        stream.WriteAsync(new[] { (byte)(width >> 8), (byte)width, (byte)(height >> 8), (byte)height }, 0, 4, token);

    // The initial size has no marker. Later updates share the frame/pong writer.
    internal Task ResizeAsync(Stream stream, int width, int height, CancellationToken token)
    {
        if (!DesktopQuality.FitsFrame(width, height) || ((width | height) & 1) != 0)
            throw new InvalidDataException("桌面视频尺寸无效。");
        return WriteAsync(stream, new byte[] { 0xff, 0xff, 0xff, 0xff,
            (byte)(width >> 8), (byte)width, (byte)(height >> 8), (byte)height }, 8, token);
    }

    internal Task FrameAsync(Stream stream, ArraySegment<byte> frame, CancellationToken token)
    {
        if (frame.Offset != HeaderSize || frame.Count is < 5 or > DesktopVideo.AccessUnits.Limit)
            throw new InvalidDataException("视频帧长度无效。");
        // AccessUnits reserves four bytes before its borrowed payload. Send
        // exactly this frame in one write, never the unused tail or next AUD.
        var packet = frame.Array!;
        int n = frame.Count;
        packet[0] = (byte)(n >> 24);
        packet[1] = (byte)(n >> 16);
        packet[2] = (byte)(n >> 8);
        packet[3] = (byte)n;
        return WriteAsync(stream, packet, HeaderSize + n, token);
    }

    internal Task PongAsync(Stream stream, byte[] packet, CancellationToken token) =>
        WriteAsync(stream, new byte[] { 0, 0, 0, 0, packet[1], packet[2], packet[3], packet[4] }, 8, token);

    private async Task WriteAsync(Stream stream, byte[] packet, int count, CancellationToken token)
    {
        await writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(packet, 0, count, token).ConfigureAwait(false);
        }
        finally { writer.Release(); }
    }

    public void Dispose() => certificate.Dispose();
}
