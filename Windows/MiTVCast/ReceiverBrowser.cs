using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace MiTVCast;

internal static class ReceiverBrowser
{
    private const string Service = "_mitvcast._tcp.local";
    private const int A = 1, Ptr = 12, Txt = 16, Srv = 33;
    private static readonly IPEndPoint Multicast = new(IPAddress.Parse("224.0.0.251"), 5353);

    private static Renderer Create(string name, IPAddress local, IPAddress tv, int port, string? id) =>
        new(name, "MiTVCast", "MiTVCast TV", local, new Uri($"ws://{tv}:{port}/player"), "MiTVCast/1", id);

    public static Renderer Manual(string address)
    {
        try { return Manual(address, Discovery.LanAddresses()); }
        catch (NetworkInformationException ex)
        {
            throw new IOException("无法读取电脑的局域网地址，请检查网络连接。", ex);
        }
    }

    internal static Renderer Manual(string address, (IPAddress local, IPAddress mask)[] networks)
    {
        var fields = address.Trim().Split(':');
        int port = 18765;
        if (fields.Length > 2 || (fields.Length == 2 &&
            (!int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)))
            throw new IOException("请输入电视的 IPv4 地址和有效端口，例如 192.168.1.100:18765。");
        if (IPAddress.TryParse(fields[0], out var ip) && ip.AddressFamily == AddressFamily.InterNetwork &&
            ip.ToString() == fields[0] && !networks.Any(n => n.local.Equals(ip)))
        {
            foreach (var (local, mask) in networks)
                if (IsLanHost(ip, local, mask)) return Create("MiTVCast TV", local, ip, port, null);
        }
        throw new IOException("请输入与电脑位于同一局域网的电视 IPv4 地址。");
    }

    internal static bool IsLanHost(IPAddress ip, IPAddress local, IPAddress mask)
    {
        static uint Bits(IPAddress address) => (uint)IPAddress.NetworkToHostOrder(BitConverter.ToInt32(address.GetAddressBytes(), 0));
        uint peer = Bits(ip), own = Bits(local), net = Bits(mask);
        bool privateAddress = peer >> 24 == 10 || peer >> 20 == 0xac1 || peer >> 16 == 0xc0a8;
        return privateAddress && net != 0 && peer != own && (peer & net) == (own & net)
            && (peer & ~net) != 0 && (peer & ~net) != ~net;
    }

    public static async Task<Renderer[]> SearchAsync(CancellationToken token)
    {
        var results = await Task.WhenAll(Discovery.LanAddresses().Select(n =>
            Task.Run(() => Probe(n.local, n.mask, token), token))).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return results.SelectMany(r => r).OrderBy(r => r.Name).GroupBy(r => r.Control).Select(g => g.First()).ToArray();
    }

    private static Renderer[] Probe(IPAddress local, IPAddress mask, CancellationToken token)
    {
        var peers = new Dictionary<IPAddress, Answers>();
        try
        {
            // An ephemeral source port requests a unicast mDNS reply without competing with
            // Windows or Bonjour for port 5353. Keep answers scoped to one adapter and sender.
            using var socket = new UdpClient(new IPEndPoint(local, 0));
            socket.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
            socket.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
            void Ask(byte[] query) => socket.Send(query, query.Length, Multicast);
            for (int round = 0; round < 3; round++)
            {
                token.ThrowIfCancellationRequested();
                if (round < 2) Ask(Query(Service, Ptr));
                foreach (var query in peers.Values.SelectMany(p => p.Missing()).Take(64)) Ask(query);
                var timer = Stopwatch.StartNew();
                while (timer.ElapsedMilliseconds < 750)
                {
                    token.ThrowIfCancellationRequested();
                    if (!socket.Client.Poll(50000, SelectMode.SelectRead)) continue;
                    var from = new IPEndPoint(IPAddress.Any, 0);
                    var data = socket.Receive(ref from);
                    if (from.Port != Multicast.Port || !IsLanHost(from.Address, local, mask)) continue;
                    if (!peers.TryGetValue(from.Address, out var answers))
                    {
                        if (peers.Count >= 64) continue;
                        peers[from.Address] = answers = new Answers(from.Address);
                    }
                    answers.Add(data);
                }
            }
        }
        catch (SocketException) { } // A disabled multicast route should not interfere with DLNA.
        return peers.Values.SelectMany(p => p.Devices(local)).ToArray();
    }

    private static byte[] Query(string name, int type)
    {
        var bytes = new List<byte> { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in name.Split('.'))
        {
            var data = Encoding.UTF8.GetBytes(label);
            bytes.Add((byte)data.Length);
            bytes.AddRange(data);
        }
        bytes.AddRange(new byte[] { 0, 0, (byte)type, 0, 1 });
        return bytes.ToArray();
    }

    // DNS-SD answers may be split across several responses and arrive in any order.
    internal sealed class Answers
    {
        private readonly IPAddress sender;
        private readonly HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (string host, int port)> services = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string?> ids = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> hosts = new(StringComparer.OrdinalIgnoreCase);

        public Answers(IPAddress sender) => this.sender = sender;

        public IEnumerable<byte[]> Missing()
        {
            foreach (var name in names)
            {
                if (!services.TryGetValue(name, out var srv)) yield return Query(name, Srv);
                else if (!hosts.Contains(srv.host)) yield return Query(srv.host, A);
                if (!ids.ContainsKey(name)) yield return Query(name, Txt);
            }
        }

        public IEnumerable<Renderer> Devices(IPAddress local)
        {
            foreach (var name in names)
            {
                if (!services.TryGetValue(name, out var srv) || !hosts.Contains(srv.host)) continue;
                ids.TryGetValue(name, out var id);
                yield return Create(name.Substring(0, name.Length - Service.Length - 1), local, sender, srv.port, id);
            }
        }

        public void Add(byte[] data)
        {
            if (data.Length is < 12 or > 9000) return;
            try
            {
                // Validate the whole packet before adding any of its records.
                var records = new Packet(data).Read().ToArray();
                foreach (var (name, type, value, port, expired) in records)
                {
                    if (names.Count + services.Count + ids.Count + hosts.Count >= 256) break;
                    if (type == Ptr && name.Equals(Service, StringComparison.OrdinalIgnoreCase) && Instance(value))
                    {
                        if (expired) names.Remove(value); else names.Add(value);
                    }
                    else if (type == Srv && Instance(name) && value.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
                    {
                        if (expired || port == 0) services.Remove(name); else services[name] = (value, port);
                    }
                    else if (type == Txt && Instance(name))
                    {
                        if (expired) ids.Remove(name);
                        else ids[name] = value.Length == 36 && Guid.TryParseExact(value, "D", out _) ? value : null;
                    }
                    else if (type == A && value == sender.ToString())
                    {
                        if (expired) hosts.Remove(name); else hosts.Add(name);
                    }
                }
            }
            catch (InvalidDataException) { }
            catch (DecoderFallbackException) { }
        }

        private static bool Instance(string name) =>
            name.EndsWith("." + Service, StringComparison.OrdinalIgnoreCase) && name.IndexOf('.') == name.Length - Service.Length - 1;
    }

    private sealed class Packet
    {
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private readonly byte[] bytes;
        private int position;
        public Packet(byte[] bytes) => this.bytes = bytes;

        private int U16()
        {
            if (position + 2 > bytes.Length) throw new InvalidDataException();
            int value = bytes[position] << 8 | bytes[position + 1];
            position += 2;
            return value;
        }

        private string Name()
        {
            var labels = new List<string>();
            int next = -1, length = 0, jumps = 0;
            while (position < bytes.Length)
            {
                int count = bytes[position++];
                if (count == 0)
                {
                    if (next >= 0) position = next;
                    return string.Join(".", labels);
                }
                if ((count & 0xc0) == 0xc0)
                {
                    if (position >= bytes.Length || ++jumps > 16) throw new InvalidDataException();
                    int pointer = (count & 0x3f) << 8 | bytes[position++];
                    if (pointer < 12 || pointer >= position - 2) throw new InvalidDataException();
                    if (next < 0) next = position;
                    position = pointer;
                    continue;
                }
                length += count + 1;
                if (length > 254 || count > 63 || position + count > bytes.Length) throw new InvalidDataException();
                string label = Utf8.GetString(bytes, position, count);
                if (label.Contains(".") || label.Any(char.IsControl)) throw new InvalidDataException();
                labels.Add(label);
                position += count;
            }
            throw new InvalidDataException();
        }

        public IEnumerable<(string name, int type, string value, int port, bool expired)> Read()
        {
            U16();
            if ((U16() & 0xf80f) != 0x8000) yield break;
            int questions = U16(), answers = U16() + U16() + U16();
            if (questions > 64 || answers > 256) yield break;
            for (int i = 0; i < questions; i++) { Name(); U16(); U16(); }
            for (int i = 0; i < answers; i++)
            {
                string name = Name();
                int type = U16(), family = U16() & 0x7fff;
                bool expired = (U16() | U16()) == 0;
                int size = U16(), end = position + size;
                if (end > bytes.Length) throw new InvalidDataException();
                string value = "";
                int port = 0;
                if (family != 1) { position = end; continue; }
                switch (type)
                {
                    case Ptr:
                        value = Name();
                        break;
                    case Srv:
                        U16(); U16(); port = U16();
                        value = Name();
                        break;
                    case Txt:
                        while (position < end)
                        {
                            int count = bytes[position++];
                            if (position + count > end) throw new InvalidDataException();
                            var field = Encoding.ASCII.GetString(bytes, position, count);
                            if (field.StartsWith("receiverID=", StringComparison.OrdinalIgnoreCase)) value = field.Substring(11);
                            position += count;
                        }
                        break;
                    case A when size == 4:
                        value = $"{bytes[position]}.{bytes[position + 1]}.{bytes[position + 2]}.{bytes[position + 3]}";
                        position += 4;
                        break;
                    default:
                        position = end;
                        continue;
                }
                if (position != end) throw new InvalidDataException();
                yield return (name, type, value, port, expired);
            }
        }
    }
}
