using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace MiTVCast;

internal sealed class TVMessage
{
    private readonly Dictionary<string, object> fields;
    public string Operation => Text("op") ?? "";
    public string? Text(string key) => fields.TryGetValue(key, out var value) ? value as string : null;
    public int? Number(string key) => fields.TryGetValue(key, out var value) && value is int n && n >= 0 ? n : null;
    public int? LiveSeekSeconds(string url, int duration) =>
        fields.Count == 3 && Operation == "liveSeek" && Text("url") == url &&
        Number("seconds") is int seconds && seconds < duration ? seconds : null;

    public TVMessage(string json)
    {
        var parser = new JavaScriptSerializer { MaxJsonLength = 65536, RecursionLimit = 6 };
        fields = parser.DeserializeObject(json) as Dictionary<string, object> ??
            throw new IOException("未能识别电视端的回复。");
    }

    public static bool IsID(string? value) => value?.Length == 36 && Guid.TryParseExact(value, "D", out _);

    public static string Clean(string text, string fallback = "", int limit = 512)
    {
        string value = new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        if (value.Length == 0 || value.IndexOfAny(new[] { '/', '\\' }) >= 0) return fallback;
        return value.Length <= limit ? value : value.Substring(0, char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit);
    }
}

// Connect on the same LAN interface as the HTTP server. Upgrade this socket directly so
// a system proxy or an HTTP redirect cannot change the recipient of a video or directory.
internal sealed class ReceiverSocket : IDisposable
{
    private readonly TcpClient tcp = new(AddressFamily.InterNetwork);
    private readonly SemaphoreSlim writer = new(1, 1);
    private CancellationTokenRegistration closeOnCancel;
    private readonly int limit;
    private readonly bool library;
    private WebSocket? socket;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public string? ReceiverID { get; private set; }
    public bool SupportsLibrary { get; private set; }
    public bool SupportsMultipleLibraries { get; private set; }
    public bool SupportsThumbnails { get; private set; }
    public bool SupportsBackdrop { get; private set; }
    public bool SupportsEpisodes { get; private set; }
    public bool SupportsResume { get; private set; }
    public bool SupportsSubtitleMkv { get; private set; }
    public bool SupportsLiveSeek { get; private set; }
    public bool SupportsOnlineCast { get; private set; }
    internal bool SupportsVodCatalog { get; private set; }
    internal bool SupportsCinema { get; private set; }

    public ReceiverSocket(bool library, bool catalog = false)
    {
        this.library = library;
        limit = library || catalog ? 65536 : 16384;
    }

    public async Task ConnectAsync(Renderer tv, CancellationToken token)
    {
        var url = tv.Control;
        if (!tv.IsReceiver || url.Scheme != "ws" || url.PathAndQuery != "/player" ||
            url.HostNameType != UriHostNameType.IPv4 || url.UserInfo != "" || url.Fragment != "")
            throw new IOException("请选择 MiTVCast 电视端。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(6000);
        using var cancel = timeout.Token.Register(tcp.Close);
        try
        {
            tcp.Client.Bind(new IPEndPoint(tv.LocalIP, 0));
            tcp.NoDelay = true;
            // The library may be idle indefinitely. Detect a lost Wi-Fi connection independently of reads.
            var keepAlive = new uint[] { 1, 15000, 1000 }.SelectMany(BitConverter.GetBytes).ToArray();
            tcp.Client.IOControl(IOControlCode.KeepAliveValues, keepAlive, null);
            await tcp.ConnectAsync(IPAddress.Parse(tv.IP), url.Port).ConfigureAwait(false);
            var stream = tcp.GetStream();
            await UpgradeAsync(stream, url).ConfigureAwait(false);
            const int block = 8192;
            socket = WebSocket.CreateClientWebSocket(stream, null, block, block, TimeSpan.FromSeconds(15),
                false, WebSocket.CreateClientBuffer(block, block));
            var hello = await ReadAsync(timeout.Token).ConfigureAwait(false);
            if (hello.Operation != "hello" || hello.Number("version") != 1)
                throw new IOException("电视端协议不兼容，请更新 MiTVCast TV。");
            var id = hello.Text("receiverID");
            if (TVMessage.IsID(id)) ReceiverID = id;
            SupportsLibrary = hello.Number("library") == 1 && ReceiverID != null;
            SupportsMultipleLibraries = hello.Number("libraries") == 1;
            SupportsThumbnails = library && SupportsMultipleLibraries && hello.Number("thumbnail") == 1;
            SupportsBackdrop = SupportsThumbnails && hello.Number("backdrop") == 1;
            SupportsEpisodes = library && SupportsLibrary && hello.Number("episodes") == 1;
            SupportsResume = !library && hello.Number("resume") == 1;
            SupportsSubtitleMkv = !library && hello.Number("subtitleMkv") == 1;
            SupportsLiveSeek = !library && hello.Number("liveSeek") == 1;
            SupportsOnlineCast = !library && hello.Number("onlineCast") == 1 && ReceiverID != null;
            SupportsVodCatalog = !library && hello.Number("vodCatalog") == 1 && ReceiverID != null;
            SupportsCinema = SupportsVodCatalog && hello.Number("cinema") == 1;
            if (library && !SupportsLibrary)
                throw new IOException("电视端不支持目录共享，请更新 MiTVCast TV。");
            if (tv.ReceiverID != null && !string.Equals(tv.ReceiverID, ReceiverID, StringComparison.OrdinalIgnoreCase))
                throw new IOException("接收设备已变化，请重新确认电视。");
            // Framework NetworkStream reads do not reliably observe token cancellation.
            // Closing the TCP socket releases an idle library immediately on Stop or exit.
            closeOnCancel = token.Register(tcp.Close);
        }
        catch (Exception ex)
        {
            Dispose();
            token.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested) throw new IOException("电视端连接超时，请检查网络。", ex);
            if (ex is IOException && ex.InnerException == null) throw;
            throw new IOException("连接失败，请在电视上打开 MiTVCast 并确认接收地址。", ex);
        }
    }

    private static async Task UpgradeAsync(NetworkStream stream, Uri url)
    {
        var nonce = new byte[16];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(nonce);
        string key = Convert.ToBase64String(nonce);
        byte[] request = Encoding.ASCII.GetBytes($"GET /player HTTP/1.1\r\nHost: {url.Authority}\r\n" +
            $"Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n\r\n");
        await stream.WriteAsync(request, 0, request.Length).ConfigureAwait(false);
        // Never read past the delimiter: the TV may send its first WebSocket frame with the upgrade.
        byte[] data = new byte[8192];
        int used = 0;
        while (used < data.Length)
        {
            if (await stream.ReadAsync(data, used, 1).ConfigureAwait(false) == 0) break;
            used++;
            if (used < 4 || data[used - 4] != 13 || data[used - 3] != 10 || data[used - 2] != 13 || data[used - 1] != 10)
                continue;
            var lines = Encoding.ASCII.GetString(data, 0, used).Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            using var sha = SHA1.Create(); // RFC 6455 Sec-WebSocket-Accept
            string accept = Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            string? Header(string name) => lines.Skip(1).FirstOrDefault(line => line.StartsWith(name + ":",
                StringComparison.OrdinalIgnoreCase))?.Substring(name.Length + 1).Trim();
            if (lines.Length > 0 && lines[0].StartsWith("HTTP/1.1 101 ", StringComparison.Ordinal) &&
                string.Equals(Header("Upgrade"), "websocket", StringComparison.OrdinalIgnoreCase) &&
                Header("Connection")?.Split(',').Any(v => v.Trim().Equals("Upgrade", StringComparison.OrdinalIgnoreCase)) == true &&
                Header("Sec-WebSocket-Accept") == accept) return;
            break;
        }
        throw new IOException("电视端握手失败，请确认接收地址。");
    }

    // Called before the player starts its continuous state reader. The initial
    // state and idle heartbeats can already be queued ahead of the response.
    public async Task<int> ResumeAsync(string mediaId, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(6000);
        using var close = timeout.Token.Register(tcp.Close);
        try
        {
            await SendAsync(new { op = "resume", mediaId }, timeout.Token).ConfigureAwait(false);
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                var reply = await ReadAsync(timeout.Token).ConfigureAwait(false);
                // No URL has been loaded on this connection yet.
                if (reply.Operation is "state" or "heartbeat" or "liveSeek") continue;
                if (reply.Operation == "resume" && reply.Text("mediaId") == mediaId &&
                    reply.Number("seconds") is int seconds && seconds <= 604800)
                    return seconds;
                throw new IOException("电视端返回了无效的播放进度。");
            }
        }
        catch (Exception ex) when (timeout.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            throw new IOException("读取电视播放进度超时，请重新投屏。", ex);
        }
    }

    public async Task<TVMessage> ReadAsync(CancellationToken token)
    {
        var data = new byte[limit];
        int length = 0;
        while (length < limit)
        {
            var part = await socket!.ReceiveAsync(new ArraySegment<byte>(data, length, limit - length), token).ConfigureAwait(false);
            if (part.MessageType != WebSocketMessageType.Text) throw new IOException("电视端连接已关闭。");
            length += part.Count;
            if (part.EndOfMessage) return new TVMessage(Utf8.GetString(data, 0, length));
        }
        throw new IOException("电视端消息过长。");
    }

    internal static byte[] Encode(object fields) => Utf8.GetBytes(new JavaScriptSerializer().Serialize(fields));

    public Task SendAsync(object fields, CancellationToken token, CancellationToken obsolete = default) =>
        SendEncodedAsync(Encode(fields), token, obsolete);

    internal async Task SendEncodedAsync(byte[] data, CancellationToken token, CancellationToken obsolete = default)
    {
        if (data.Length > limit) throw new IOException("本页文件信息过长。");
        // A page change can drop a pending thumbnail but must never abort an in-flight WebSocket frame.
        await writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (obsolete.IsCancellationRequested) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(6000);
            await socket!.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Text, true, timeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            token.ThrowIfCancellationRequested();
            throw new IOException("发送指令失败，请检查电视端连接。", ex);
        }
        finally { writer.Release(); }
    }

    public void Dispose()
    {
        closeOnCancel.Dispose();
        tcp.Close();
        socket?.Dispose();
    }
}
