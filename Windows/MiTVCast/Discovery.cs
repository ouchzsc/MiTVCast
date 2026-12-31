using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace MiTVCast;

internal sealed class Renderer
{
    public string Name { get; }
    public string Manufacturer { get; }
    public string Model { get; }
    public IPAddress LocalIP { get; }
    public Uri Control { get; }
    public string IP => Control.Host;
    public string Service { get; }
    public string? ReceiverID { get; }
    public bool IsReceiver => Service == "MiTVCast/1";
    public string Label => IsReceiver ? "MiTVCast 电视端" :
        Model.Equals("hyperDLNA", StringComparison.OrdinalIgnoreCase) ? "小米原生 DLNA" : Name;
    public bool Xiaomi => Regex.IsMatch($"{Manufacturer} {Model} {Name}", "xiaomi|小米|redmi|mitv|mi tv|hyperdlna", RegexOptions.IgnoreCase);
    public int Rank => IsReceiver ? -1 : Regex.IsMatch($"{Name} {Model}", "hyperdlna", RegexOptions.IgnoreCase) ? 0 :
        Regex.IsMatch($"{Name} {Model}", "qqlivetv|极光tv|央视频|mitv-mftp|投屏助手", RegexOptions.IgnoreCase) ? 3 :
        Xiaomi ? 1 : 2;

    public Renderer(string name, string manufacturer, string model, IPAddress local, Uri control, string service,
        string? receiverID = null)
    {
        Name = name;
        Manufacturer = manufacturer;
        Model = model;
        LocalIP = local;
        Control = control;
        Service = service;
        ReceiverID = receiverID;
    }

    public Renderer WithID(string id) => new(Name, Manufacturer, Model, LocalIP, Control, Service, id);

    public static Renderer[] Ordered(IEnumerable<Renderer> devices) => devices.OrderBy(r => r.Rank)
        .ThenBy(r => r.Name).ThenBy(r => r.Control.AbsoluteUri).GroupBy(r => r.Control)
        .Select(g => g.FirstOrDefault(r => r.ReceiverID != null) ?? g.First()).ToArray();

    public static Renderer? Preferred(IEnumerable<Renderer> devices, Renderer? previous, bool pinned = false)
    {
        if (previous == null) return devices.FirstOrDefault(d => d.IsReceiver || d.Xiaomi);
        var sameTV = devices.Where(d => d.IP == previous.IP).ToList();
        if (!pinned && (previous.IsReceiver || sameTV.FirstOrDefault()?.IsReceiver == true))
            return sameTV.FirstOrDefault();
        var matches = sameTV.Where(d => d.IsReceiver == previous.IsReceiver && d.Name == previous.Name &&
            d.Model == previous.Model && d.Manufacturer == previous.Manufacturer).ToList();
        return sameTV.FirstOrDefault(d => d.Control == previous.Control) ?? (matches.Count == 1 ? matches[0] : null);
    }
}

internal static class Upnp
{
    // LAN requests must not follow redirects or send proxy credentials or cookies.
    internal static readonly HttpClient Http = new(new HttpClientHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false
    }) { MaxResponseContentBufferSize = 256 * 1024, Timeout = TimeSpan.FromSeconds(8) };

    public static XElement Parse(string text)
    {
        using var reader = XmlReader.Create(new StringReader(text.TrimStart('\uFEFF')), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 256 * 1024
        });
        return XElement.Load(reader);
    }

    public static IEnumerable<XElement> Children(this XElement parent, string key) =>
        parent.Elements().Where(e => e.Name.LocalName == key);

    public static string Field(this XElement parent, string key) =>
        parent.Children(key).FirstOrDefault()?.Value.Trim() ?? "";
}

internal static class Discovery
{
    private static readonly IPEndPoint Multicast = new(IPAddress.Parse("239.255.255.250"), 1900);
    private const string ServicePattern = @"\Aurn:schemas-upnp-org:service:AVTransport:[1-9][0-9]{0,8}\z";

    private static Uri? Endpoint(string value, string host, Uri? basis = null)
    {
        Uri? url;
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (basis == null) Uri.TryCreate(value, UriKind.Absolute, out url);
        else Uri.TryCreate(basis, value, out url);
        return url != null && url.Scheme == "http" && url.Host == host && url.Port > 0 &&
            url.UserInfo == "" && url.Fragment == "" ? url : null;
    }

    internal static Uri? Location(string reply, IPAddress sender)
    {
        using var lines = new StringReader(reply);
        if (!Regex.IsMatch(lines.ReadLine() ?? "", @"^HTTP/1\.[01] +200( |$)")) return null;
        while (lines.ReadLine() is string line && line.Length > 0)
            if (line.StartsWith("location:", StringComparison.OrdinalIgnoreCase))
                return Endpoint(line.Substring(9).Trim(), sender.ToString());
        return null;
    }

    internal static IEnumerable<Renderer> ParseDevices(string text, Uri location, IPAddress local)
    {
        var root = Upnp.Parse(text);
        string baseName = root.Field("URLBase");
        var basis = baseName.Length == 0 ? location : Endpoint(baseName, location.Host, location);
        if (basis == null) yield break;
        foreach (var device in root.Descendants().Where(e => e.Name.LocalName == "device"))
        {
            if (!device.Field("deviceType").StartsWith("urn:schemas-upnp-org:device:MediaRenderer:", StringComparison.Ordinal)) continue;
            foreach (var service in device.Children("serviceList").SelectMany(x => x.Children("service")))
            {
                string type = service.Field("serviceType");
                if (!Regex.IsMatch(type, ServicePattern)) continue;
                Uri? target = Endpoint(service.Field("controlURL"), location.Host, basis);
                if (target == null) continue;
                string name = device.Field("friendlyName"), model = device.Field("modelName");
                if (name == "") name = model == "" ? location.Host : model;
                yield return new Renderer(name, device.Field("manufacturer"), model, local, target, type);
            }
        }
    }

    private static async Task<Renderer[]> DescribeAsync(Uri location, IPAddress local, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(3000);
        try
        {
            using var response = await Upnp.Http.GetAsync(location, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK) return Array.Empty<Renderer>();
            // Some Xiaomi services quote "utf-8" in Content-Type, which .NET Framework misreads.
            var data = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            return ParseDevices(Encoding.UTF8.GetString(data), location, local).ToArray();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or XmlException
            or InvalidOperationException or IOException or ArgumentException or FormatException)
        {
            return Array.Empty<Renderer>(); // One malformed or slow device must not hide the rest.
        }
    }

    internal static (IPAddress local, IPAddress mask)[] LanAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.SupportsMulticast &&
                n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211
                    or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && a.IPv4Mask != null)
            .Select(a => (a.Address, a.IPv4Mask)).ToArray();

    public static async Task<Renderer[]> SearchAsync(CancellationToken token)
    {
        var addresses = LanAddresses();
        if (addresses.Length == 0) throw new IOException("请连接无线或有线局域网后重试。");
        return await SearchAsync(addresses, Multicast, token).ConfigureAwait(false);
    }

    public static async Task<Renderer[]> SearchAllAsync(CancellationToken token)
    {
        var native = ReceiverBrowser.SearchAsync(token);
        var dlna = SearchAsync(token);
        try { await Task.WhenAll(native, dlna).ConfigureAwait(false); }
        catch when (native.Status == TaskStatus.RanToCompletion && native.Result.Length > 0 ||
                    dlna.Status == TaskStatus.RanToCompletion && dlna.Result.Length > 0)
        {
            token.ThrowIfCancellationRequested(); // Either protocol can work on its own.
        }
        return Renderer.Ordered(new[] { native, dlna }.Where(t => t.Status == TaskStatus.RanToCompletion)
            .SelectMany(t => t.Result));
    }

    internal static async Task<Renderer[]> SearchAsync((IPAddress local, IPAddress mask)[] addresses,
        IPEndPoint destination, CancellationToken token)
    {
        var batches = await Task.WhenAll(addresses.Select(a =>
            Task.Run(() => Probe(a.local, a.mask, destination, token), token))).ConfigureAwait(false);
        if (!batches.Any(b => b.sent)) throw new IOException("无法搜索电视，请检查局域网连接和防火墙设置。");
        var descriptions = batches.SelectMany(b => b.locations.Select(url => (url, b.local)))
            .GroupBy(item => item.url).Take(64)
            .Select(group => DescribeAsync(group.Key, group.First().local, token));
        var results = await Task.WhenAll(descriptions).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return Renderer.Ordered(results.SelectMany(x => x));
    }

    private static (bool sent, IPAddress local, HashSet<Uri> locations) Probe(
        IPAddress local, IPAddress mask, IPEndPoint destination, CancellationToken token)
    {
        var locations = new HashSet<Uri>();
        bool sent = false;
        try
        {
            using var socket = new UdpClient(new IPEndPoint(local, 0));
            byte[] own = local.GetAddressBytes(), bits = mask.GetAddressBytes();
            if (destination.Equals(Multicast))
            {
                socket.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, own);
                socket.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
            }
            // Repeat once for slow players, and once more if both SSDP rounds were lost.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (attempt == 2 && locations.Count > 0) break;
                foreach (var type in new[] { "device:MediaRenderer:1", "service:AVTransport:1", "device:MediaRenderer:2" })
                {
                    byte[] packet = Encoding.ASCII.GetBytes($"M-SEARCH * HTTP/1.1\r\nHOST: {Multicast}\r\n" +
                        "MAN: \"ssdp:discover\"\r\nMX: 1\r\nST: urn:schemas-upnp-org:" + type + "\r\n\r\n");
                    socket.Send(packet, packet.Length, destination);
                    sent = true;
                }
                var clock = Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < 1250 && locations.Count < 64)
                {
                    token.ThrowIfCancellationRequested();
                    if (!socket.Client.Poll(50000, SelectMode.SelectRead)) continue;
                    var sender = new IPEndPoint(IPAddress.Any, 0);
                    byte[] packet = socket.Receive(ref sender);
                    if (packet.Length > 8192 || local.Equals(sender.Address)) continue;
                    var peer = sender.Address.GetAddressBytes();
                    if (Enumerable.Range(0, 4).Any(i => ((own[i] ^ peer[i]) & bits[i]) != 0)) continue;
                    var url = Location(Encoding.UTF8.GetString(packet), sender.Address);
                    if (url != null) locations.Add(url);
                }
            }
        }
        catch (SocketException) { } // VPNs and inactive adapters can reject multicast.
        return (sent, local, locations);
    }
}
