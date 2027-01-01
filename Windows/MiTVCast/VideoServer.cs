using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MiTVCast;

// One session owns a read-locked file, an ephemeral port and a fresh URL for exactly one renderer.
internal sealed class VideoServer : IDisposable
{
    internal static readonly Dictionary<string, string> Formats = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mp4"] = "video/mp4", [".m4v"] = "video/mp4", [".mov"] = "video/quicktime",
        [".mkv"] = "video/x-matroska", [".webm"] = "video/webm", [".avi"] = "video/x-msvideo",
        [".mpeg"] = "video/mpeg", [".mpg"] = "video/mpeg", [".vob"] = "video/mpeg",
        [".ts"] = "video/mp2t", [".mts"] = "video/mp2t", [".m2ts"] = "video/mp2t",
        [".wmv"] = "video/x-ms-wmv", [".flv"] = "video/x-flv", [".3gp"] = "video/3gpp",
        [".ogv"] = "video/ogg", [".rmvb"] = "application/vnd.rn-realmedia-vbr"
    };

    private readonly TcpListener listener;
    private readonly HashSet<TcpClient> clients = new();
    private readonly FileStream file;
    private readonly IDisposable? pin;
    private readonly IPAddress peer;
    private int offset;
    private int? subtitleStream;
    private Uri? url;
    private readonly CancellationTokenSource stop = new();
    private int encoders;
    private long bytes;
    private volatile bool failed;
    public long Bytes => Interlocked.Read(ref bytes);
    public bool EncodingFailed => failed && Volatile.Read(ref encoders) == 0;
    public bool Live => offset >= 0;
    public int Offset => Math.Max(0, offset);
    public string Features => (Live ? "DLNA.ORG_OP=00;DLNA.ORG_CI=1" : "DLNA.ORG_OP=01;DLNA.ORG_CI=0") +
        ";DLNA.ORG_FLAGS=01700000000000000000000000000000";
    public string Mime { get; private set; }
    public long Size { get; }
    public Uri Url => url ?? throw new InvalidOperationException("视频服务尚未启动。");
    public string MediaId => LibraryEntry.MediaId(file);
    public string Title => Path.GetFileNameWithoutExtension(file.Name);

    public static FileStream Open(string path)
    {
        if (!Formats.ContainsKey(Path.GetExtension(path)) || path.StartsWith(@"\\") ||
            !Path.IsPathRooted(path) || path.IndexOf(':', 2) >= 0)
            throw new IOException("请选择本地视频文件，例如 MP4、MOV 或 MKV。");
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > 0) return stream;
        stream.Dispose();
        throw new IOException("视频文件为空，请重新选择。");
    }

    public VideoServer(string path, Renderer tv, int? liveOffset = null, LibraryVideo? selection = null)
    {
        peer = IPAddress.Parse(tv.IP);
        if (tv.LocalIP.Equals(IPAddress.Any) || peer.Equals(IPAddress.Any)) throw new IOException("请重新搜索电视。");
        offset = liveOffset ?? -1;
        string ext = Live ? ".ts" : Path.GetExtension(path).ToLowerInvariant();
        listener = new TcpListener(tv.LocalIP, 0);
        pin = selection?.Pin();
        try { file = Open(path); }
        catch { pin?.Dispose(); throw; }
        try
        {
            selection?.Validate(file);
            Mime = Formats[ext];
            Size = file.Length;
            // The TV owns live resume points. Keep the file pinned while negotiating
            // the start time and container. DLNA always uses TS for converted audio.
            if (!tv.IsReceiver || !Live) Start(ext);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public async Task StartLiveAsync(int seconds, bool supportsSubtitleMkv, CancellationToken token)
    {
        if (!Live || url != null || seconds < 0) throw new InvalidOperationException();
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(token, stop.Token);
        // Probe the pinned file, not a potentially stale preview. Never change the
        // wire format of direct play or the legacy audio-only compatibility stream.
        var info = supportsSubtitleMkv
            ? await Task.Run(() => MediaTools.Inspect(file.Name, pending.Token, metadataOnly: true), pending.Token)
            : null;
        // A stopped session must not publish or reopen a listener after the probe.
        lock (listener)
        {
            pending.Token.ThrowIfCancellationRequested();
            if (url != null) throw new InvalidOperationException();
            subtitleStream = info?.SubtitleStream;
            offset = seconds;
            string extension = subtitleStream.HasValue ? ".mkv" : ".ts";
            Mime = Formats[extension];
            Start(extension);
        }
    }

    private void Start(string extension)
    {
        listener.Start(8);
        // The TV whitelists /<hyphenated UUID>/video.<extension>.
        url = new Uri($"http://{listener.LocalEndpoint}/{Guid.NewGuid():D}/video{extension}");
        _ = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                lock (clients)
                {
                    if (stop.IsCancellationRequested || clients.Count >= 8 ||
                        !peer.Equals(((IPEndPoint)client.Client.RemoteEndPoint).Address))
                    {
                        client.Close();
                        continue;
                    }
                    clients.Add(client);
                }
                _ = Task.Run(() => Handle(client));
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException or InvalidOperationException)
            {
                if (!stop.IsCancellationRequested) await Task.Delay(100).ConfigureAwait(false);
            }
        }
    }

    private void Handle(TcpClient client)
    {
        try
        {
            client.ReceiveTimeout = 10000;
            using var stream = client.GetStream();
            var buffer = new byte[16384];
            int length = 0;
            while (length < buffer.Length)
            {
                int read = stream.Read(buffer, length, buffer.Length - length);
                if (read == 0) return;
                int start = Math.Max(0, length - 3);
                length += read;
                for (int i = start; i + 3 < length; i++)
                {
                    if (buffer[i] == 13 && buffer[i + 1] == 10 && buffer[i + 2] == 13 && buffer[i + 3] == 10)
                    {
                        Serve(stream, Encoding.ASCII.GetString(buffer, 0, i));
                        return;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            // Players routinely close a request early to seek, probe or stop.
        }
        finally
        {
            lock (clients) clients.Remove(client);
            client.Close();
        }
    }

    internal static (long first, long last)? ByteRange(string text, long size)
    {
        if (!text.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return null;
        var pair = text.Substring(6).Split('-');
        if (pair.Length != 2) return null;
        bool Parse(string value, out long number) =>
            long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);
        if (pair[0] == "")
            return Parse(pair[1], out long n) && n > 0 ? (Math.Max(0, size - n), size - 1) : null;
        if (!Parse(pair[0], out long first) || first >= size) return null;
        if (pair[1] == "") return (first, size - 1);
        return Parse(pair[1], out long last) && last >= first ? (first, Math.Min(size - 1, last)) : null;
    }

    private void Serve(NetworkStream stream, string request)
    {
        void Headers(string status, string fields)
        {
            byte[] data = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\n{fields}Connection: close\r\n\r\n");
            stream.Write(data, 0, data.Length);
        }
        void Reject(string status, string extra = "") => Headers(status, extra + "Content-Length: 0\r\n");
        void Send(byte[] data, int count)
        {
            stream.Write(data, 0, count);
            Interlocked.Add(ref bytes, count);
        }

        var lines = request.Split(new[] { "\r\n" }, StringSplitOptions.None);
        var start = lines[0].Split(' ');
        if (start.Length != 3) { Reject("400 Bad Request"); return; }
        if (start[1] != Url.AbsolutePath) { Reject("404 Not Found"); return; }
        if (start[0] is not ("HEAD" or "GET")) { Reject("405 Method Not Allowed", "Allow: GET, HEAD\r\n"); return; }

        string common = $"Content-Type: {Mime}\r\ntransferMode.dlna.org: Streaming\r\ncontentFeatures.dlna.org: {Features}\r\n";
        if (Live)
        {
            if (start[0] == "HEAD") { Headers("200 OK", common + "Accept-Ranges: none\r\n"); return; }
            if (Interlocked.Increment(ref encoders) > 2)
            {
                Interlocked.Decrement(ref encoders);
                Reject("503 Service Unavailable");
                return;
            }
            try
            {
                Headers("200 OK", common + "Accept-Ranges: none\r\n");
                failed = false;
                if (!MediaTools.Transcode(file.Name, offset, Send, stop.Token, subtitleStream)) failed = true;
            }
            finally { Interlocked.Decrement(ref encoders); }
            return;
        }

        string status = "200 OK";
        long first = 0, last = Size - 1;
        var ranges = lines.Skip(1).Where(l => l.StartsWith("Range:", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (ranges.Length > 0)
        {
            var range = ByteRange(ranges[0].Substring(6).Trim(), Size);
            if (ranges.Length != 1 || range == null)
            {
                Reject("416 Range Not Satisfiable", $"Content-Range: bytes */{Size}\r\n");
                return;
            }
            (first, last) = range.Value;
            status = "206 Partial Content";
            common += $"Content-Range: bytes {first}-{last}/{Size}\r\n";
        }
        Headers(status, common + $"Accept-Ranges: bytes\r\nContent-Length: {last - first + 1}\r\n");
        if (start[0] == "HEAD") return;

        var buffer = new byte[256 * 1024];
        while (first <= last && !stop.IsCancellationRequested)
        {
            int count;
            // Keep the file pinned, but never hold its lock during a network write.
            lock (file)
            {
                file.Position = first;
                count = file.Read(buffer, 0, (int)Math.Min(buffer.Length, last - first + 1));
            }
            if (count == 0) break;
            Send(buffer, count);
            first += count;
        }
    }

    public void Dispose()
    {
        if (stop.IsCancellationRequested) return;
        stop.Cancel();
        lock (listener) listener.Stop();
        lock (clients)
            foreach (var client in clients) client.Close();
        lock (file) file.Dispose();
        pin?.Dispose();
    }
}
