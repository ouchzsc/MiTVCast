using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace MiTVCast;

// Signed MC2 metadata offer. TCP request = 32 ASCII token bytes.
// Response = one big-endian UInt32 length and the bytes bound to the signed digest.
internal sealed class LibraryBlob : IDisposable
{
    private const int Limit = 512 * 1024;
    private static IOException Failure() => new("共享视频数据已失效，请刷新后重试。");
    private static string Digest(byte[] data)
    {
        using var sha = SHA256.Create();
        return PeerIdentity.Hex(sha.ComputeHash(data));
    }

    private readonly TcpListener listener;
    private readonly Timer timer;
    private readonly object gate = new();
    private TcpClient? active;
    private bool stopped;
    public string Offer { get; }

    public LibraryBlob(byte[] data, IPAddress localIP, IPAddress peerIP)
    {
        if (data.Length is < 1 or > Limit) throw Failure();
        RequireLan(peerIP);
        RequireLan(localIP);
        string token = PeerPacket.RandomHex();
        listener = new TcpListener(localIP, 0);
        try
        {
            listener.Start(2);
            Offer = $"blob,{((IPEndPoint)listener.LocalEndpoint).Port},{token},{Digest(data)}";
            timer = new Timer(_ => Dispose(), null, 15000, Timeout.Infinite);
            _ = ServeAsync(data, peerIP, token);
        }
        catch (SocketException) { listener.Stop(); throw Failure(); }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (stopped) return;
            stopped = true;
            timer.Dispose();
            listener.Stop();
            active?.Close();
        }
    }

    private static bool SocketError(Exception e) =>
        e is IOException or SocketException or InvalidOperationException or OperationCanceledException;

    private async Task ServeAsync(byte[] data, IPAddress peer, string token)
    {
        try
        {
            // Accept one candidate at a time with a shared 15-second lifetime.
            for (int i = 0; i < 8; i++)
            {
                using var client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                lock (gate)
                {
                    if (stopped) return;
                    active = client;
                }
                try
                {
                    if (client.Client?.RemoteEndPoint is not IPEndPoint remote || !remote.Address.Equals(peer)) continue;
                    using var timeout = new CancellationTokenSource(5000);
                    using var registration = timeout.Token.Register(client.Close);
                    var stream = client.GetStream();
                    byte[] request = await ReadAsync(stream, 32).ConfigureAwait(false);
                    if (Encoding.ASCII.GetString(request) != token) continue;
                    byte[] header = BitConverter.GetBytes(IPAddress.HostToNetworkOrder(data.Length));
                    await stream.WriteAsync(header, 0, header.Length).ConfigureAwait(false);
                    await stream.WriteAsync(data, 0, data.Length).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (SocketError(ex)) { }
                finally { lock (gate) active = null; }
            }
        }
        catch (Exception ex) when (SocketError(ex)) { }
        finally { Dispose(); }
    }

    private static async Task<byte[]> ReadAsync(NetworkStream stream, int count)
    {
        var bytes = new byte[count];
        for (int at = 0; at < count;)
        {
            int read = await stream.ReadAsync(bytes, at, count - at).ConfigureAwait(false);
            if (read == 0) throw Failure();
            at += read;
        }
        return bytes;
    }

    public static async Task<byte[]> FetchAsync(string offer, IPAddress peerIP, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        RequireLan(peerIP);
        var (port, ticket, digest) = Fields(offer, "blob");
        if (!PeerPacket.ValidHex(ticket) || !PeerPacket.ValidHex(digest, 64)) throw Failure();
        using var client = new TcpClient(AddressFamily.InterNetwork);
        // Framework NetworkStream may ignore cancellation. Close only this offer's socket.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(8000);
        using var registration = timeout.Token.Register(client.Close);
        try
        {
            await client.ConnectAsync(peerIP, port).ConfigureAwait(false);
            var stream = client.GetStream();
            var request = Encoding.ASCII.GetBytes(ticket);
            await stream.WriteAsync(request, 0, request.Length).ConfigureAwait(false);
            byte[] header = await ReadAsync(stream, 4).ConfigureAwait(false);
            int count = IPAddress.NetworkToHostOrder(BitConverter.ToInt32(header, 0));
            if (count is < 1 or > Limit) throw Failure();
            byte[] result = await ReadAsync(stream, count).ConfigureAwait(false);
            if (Digest(result) != digest) throw Failure();
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception ex) when (SocketError(ex))
        {
            token.ThrowIfCancellationRequested();
            throw Failure();
        }
    }

    private static (int port, string token, string value) Fields(string offer, string tag)
    {
        if (offer.Length > 180) throw Failure();
        var fields = offer.Split(',');
        if (fields.Length != 4 || fields[0] != tag ||
            !ushort.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out ushort port) ||
            port < 1024 || port.ToString(CultureInfo.InvariantCulture) != fields[1]) throw Failure();
        return (port, fields[2], fields[3]);
    }

    public static string StreamOffer(Uri url)
    {
        if (!url.IsAbsoluteUri || !IPAddress.TryParse(url.Host, out var host)) throw Failure();
        var path = url.AbsolutePath.Split('/');
        if (path.Length != 3 || !path[2].StartsWith("video.", StringComparison.Ordinal)) throw Failure();
        string offer = $"stream,{url.Port},{path[1]},{path[2].Substring(6)}";
        if (StreamUrl(offer, host).AbsoluteUri != url.OriginalString) throw Failure();
        return offer;
    }

    public static Uri StreamUrl(string offer, IPAddress peerIP)
    {
        RequireLan(peerIP);
        var (port, token, ext) = Fields(offer, "stream");
        if (!Guid.TryParseExact(token, "D", out Guid id) || id == Guid.Empty ||
            !token.Equals(id.ToString("D"), StringComparison.OrdinalIgnoreCase) ||
            !ext.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9') ||
            !VideoServer.Formats.ContainsKey("." + ext)) throw Failure();
        return new Uri($"http://{peerIP}:{port}/{token}/video.{ext}");
    }

    // UDP connect asks the OS for the local address without sending data.
    public static IPAddress LocalIP(IPAddress peerIP)
    {
        RequireLan(peerIP);
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(peerIP, 18768);
            if (socket.LocalEndPoint is not IPEndPoint local) throw Failure();
            RequireLan(local.Address);
            return local.Address;
        }
        catch (SocketException) { throw Failure(); }
    }

    private static void RequireLan(IPAddress address)
    {
        var b = address.GetAddressBytes();
        if (b.Length != 4 || !(b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 ||
            b[0] == 192 && b[1] == 168 || address.Equals(IPAddress.Loopback))) throw Failure();
    }
}
