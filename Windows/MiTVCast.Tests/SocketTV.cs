using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace MiTVCast.Tests;

// Loopback-only peer for the Android /player endpoint. The network handshake and
// masking are real so these tests exercise the production WebSocket implementation.
internal sealed class SocketTV : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly List<Connection> connections = new();
    public string ID { get; } = Guid.NewGuid().ToString("D");
    public Renderer Target { get; }
    public string ResumeGreeting => new JavaScriptSerializer().Serialize(new
    {
        op = "hello", version = 1, receiverID = ID, library = 1, resume = 1
    });
    public string MultiGreeting => new JavaScriptSerializer().Serialize(new
    {
        op = "hello", version = 1, receiverID = ID, library = 1, libraries = 1, torrent = 1, resume = 1
    });
    internal string SeekGreeting(object capability, int resume = 1) => new JavaScriptSerializer().Serialize(new
    {
        op = "hello", version = 1, receiverID = ID, library = 1, libraries = 1, resume, subtitleMkv = 1, liveSeek = capability
    });

    public SocketTV()
    {
        listener.Start();
        Target = new Renderer("测试电视", "MiTVCast", "MiTVCast TV", IPAddress.Loopback,
            new Uri($"ws://{listener.LocalEndpoint}/player"), "MiTVCast/1", ID);
    }

    public async Task<Connection> AcceptAsync(string? greeting = null)
    {
        using var timeout = new CancellationTokenSource(6000);
        using var stop = timeout.Token.Register(listener.Stop);
        TcpClient tcp;
        try { tcp = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
        catch (Exception) when (timeout.IsCancellationRequested) { throw new TimeoutException("No TV connection"); }
        var connection = new Connection(tcp);
        lock (connections) connections.Add(connection);
        try
        {
            var hello = greeting ?? new JavaScriptSerializer().Serialize(new
            {
                op = "hello", version = 1, name = Target.Name, receiverID = ID, library = 1
            });
            await Task.Run(() => connection.Upgrade(hello)).ConfigureAwait(false);
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    public void Dispose()
    {
        listener.Stop();
        lock (connections)
            foreach (var socket in connections) socket.Dispose();
    }

    internal sealed class Connection : IDisposable
    {
        private readonly TcpClient tcp;
        private readonly NetworkStream stream;
        private static readonly UTF8Encoding Utf8 = new(false, true);

        internal Connection(TcpClient tcp)
        {
            this.tcp = tcp;
            tcp.NoDelay = true;
            tcp.SendTimeout = tcp.ReceiveTimeout = 5000;
            stream = tcp.GetStream();
        }

        internal void Upgrade(string greeting)
        {
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
            if (reader.ReadLine() != "GET /player HTTP/1.1") throw new IOException("Unexpected WebSocket path");
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (reader.ReadLine() is string line && line != "")
            {
                int colon = line.IndexOf(':');
                if (colon <= 0 || headers.Count >= 32) throw new IOException("Bad WebSocket headers");
                headers.Add(line.Substring(0, colon), line.Substring(colon + 1).Trim());
            }
            if (headers.ContainsKey("Origin") || headers["Sec-WebSocket-Version"] != "13" ||
                !headers["Upgrade"].Equals("websocket", StringComparison.OrdinalIgnoreCase) ||
                !headers["Connection"].Equals("upgrade", StringComparison.OrdinalIgnoreCase) ||
                !headers.TryGetValue("Sec-WebSocket-Key", out var key) || Convert.FromBase64String(key).Length != 16)
                throw new IOException("Unexpected WebSocket upgrade");
            using var sha = SHA1.Create();
            var accept = Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            var reply = Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n" +
                $"Connection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n");
            stream.Write(reply, 0, reply.Length);
            Send(1, Utf8.GetBytes(greeting));
        }

        public Task SendAsync(object value) => Task.Run(() => Send(1, Utf8.GetBytes(new JavaScriptSerializer().Serialize(value))));

        private void Send(byte opcode, byte[] payload)
        {
            int n = payload.Length;
            using var frame = new MemoryStream();
            frame.WriteByte((byte)(0x80 | opcode));
            if (n < 126) frame.WriteByte((byte)n);
            else
            {
                frame.WriteByte(n < 65536 ? (byte)126 : (byte)127);
                for (int shift = n < 65536 ? 8 : 56; shift >= 0; shift -= 8)
                    frame.WriteByte((byte)((long)n >> shift));
            }
            frame.Write(payload, 0, n);
            lock (stream) frame.WriteTo(stream);
        }

        // Waiting for the pong makes assertions after queued state updates deterministic.
        internal Task SynchronizeAsync() => Task.Run(() =>
        {
            Send(9, Array.Empty<byte>());
            Read(waitForPong: true);
        });

        public Task<string> ReadAsync() => Task.Run(() => Read(waitForPong: false));

        private string Read(bool waitForPong)
        {
            int Next()
            {
                int value = stream.ReadByte();
                return value >= 0 ? value : throw new EndOfStreamException();
            }
            try
            {
                using var message = new MemoryStream();
                while (true)
                {
                    int first = Next(), second = Next(), opcode = first & 0x0f;
                    if ((first & 0x70) != 0 || (second & 128) == 0) throw new IOException("Expected a masked client frame");
                    int n = second & 127;
                    if (n >= 126)
                    {
                        int width = n == 126 ? 2 : 8;
                        n = 0;
                        for (int i = 0; i < width; i++)
                        {
                            n = n * 256 + Next();
                            if (n > 65536) throw new IOException("Oversized TV frame");
                        }
                    }
                    var mask = new[] { Next(), Next(), Next(), Next() };
                    var data = new byte[n];
                    for (int i = 0; i < n;)
                    {
                        int count = stream.Read(data, i, n - i);
                        if (count == 0) throw new EndOfStreamException();
                        i += count;
                    }
                    for (int i = 0; i < n; i++) data[i] ^= (byte)mask[i % 4];
                    if (opcode == 8) throw new EndOfStreamException();
                    if (opcode == 9) { Send(10, data); continue; }
                    if (opcode == 10) { if (waitForPong) return ""; continue; }
                    if (waitForPong || opcode != (message.Length == 0 ? 1 : 0) || message.Length + n > 65536)
                        throw new IOException("Unexpected WebSocket frame");
                    message.Write(data, 0, n);
                    if ((first & 128) != 0) return Utf8.GetString(message.ToArray());
                }
            }
            catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut })
            {
                throw new TimeoutException("Timed out waiting for a WebSocket command", ex);
            }
        }

        public void Dispose() => tcp.Close();
    }
}
