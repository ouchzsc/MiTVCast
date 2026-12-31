using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

namespace MiTVCast.Tests;

// A separate loopback renderer. No real TV is ever sent a playback command by this test.
internal sealed class Receiver : IDisposable
{
    private readonly UdpClient ssdp = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly Task udp, http;
    private const string Service = "urn:schemas-upnp-org:service:AVTransport:1";
    public Uri Description { get; }
    public IPEndPoint Destination => (IPEndPoint)ssdp.Client.LocalEndPoint;
    public string State = "STOPPED";
    public int Position;
    public string LastTitle = "";
    public int Requests;
    public int Stops;
    public string Video = "";
    public byte[]? Download;
    public bool RejectMetadata;
    public bool AutoPlay;
    public bool Live;
    public int SearchRounds;
    public string? Failure;

    public Receiver()
    {
        listener.Start();
        Description = new Uri($"http://{listener.LocalEndpoint}/device/info.xml");
        udp = Task.Run(RespondAsync);
        http = Task.Run(ServeAsync);
    }

    private async Task RespondAsync()
    {
        byte[] reply = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nLOCATION: {Description}\r\n\r\n");
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var packet = await ssdp.ReceiveAsync();
                string query = Encoding.ASCII.GetString(packet.Buffer);
                if (query.StartsWith("M-SEARCH * HTTP/1.1") && query.Contains("ssdp:discover") && query.Contains("MediaRenderer:1"))
                {
                    if (++SearchRounds <= 2) continue;
                    await ssdp.SendAsync(reply, reply.Length, packet.RemoteEndPoint);
                }
            }
        }
        catch (Exception) when (stop.IsCancellationRequested) { }
    }

    internal static string Device(string name, string model, string path) =>
        "<device><deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType>" +
        $"<friendlyName>{name}</friendlyName><manufacturer>Xiaomi</manufacturer><modelName>{model}</modelName>" +
        $"<serviceList><service><serviceType>{Service}</serviceType><controlURL>{path}</controlURL>" +
        "</service></serviceList></device>";

    private async Task ServeAsync()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                await HandleAsync(stream);
            }
        }
        catch (Exception ex) when (!stop.IsCancellationRequested) { Failure = ex.ToString(); }
        catch (Exception) when (stop.IsCancellationRequested) { }
    }

    private async Task HandleAsync(NetworkStream stream)
    {
        string first = "", line = "";
        int length = 0;
        while (true)
        {
            int c = stream.ReadByte();
            if (c < 0) return;
            if (c == '\r') continue;
            if (c != '\n') { line += (char)c; continue; }
            if (line == "") break;
            if (first == "") first = line;
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line.Split(':')[1]);
            line = "";
        }
        async Task Send(string content, int status = 200)
        {
            var data = Encoding.UTF8.GetBytes(content);
            var headers = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\n" +
                $"Content-Type: text/xml; charset=\"utf-8\"\r\nConnection: close\r\nContent-Length: {data.Length}\r\n\r\n");
            await stream.WriteAsync(headers, 0, headers.Length);
            await stream.WriteAsync(data, 0, data.Length);
        }
        if (first.StartsWith("GET /device/info.xml "))
        {
            await Send("<root xmlns=\"urn:schemas-upnp-org:device-1-0\">" + Device("视频助手", "QQLiveTV", "/secondary")
                + Device("客厅小米电视", "hyperDLNA", "control") + "</root>");
            return;
        }
        if (!first.StartsWith("POST /device/control ")) throw new Exception(first);
        var body = new byte[length];
        for (int i = 0; i < body.Length;)
        {
            int n = await stream.ReadAsync(body, i, body.Length - i);
            if (n == 0) throw new EndOfStreamException();
            i += n;
        }
        var command = Upnp.Parse(Encoding.UTF8.GetString(body)).Children("Body").Single().Elements().Single();
        if (command.Name.NamespaceName != Service || command.Field("InstanceID") != "0")
            throw new Exception("Invalid SOAP envelope");
        var name = command.Name.LocalName;
        var result = new XElement(XName.Get(name + "Response", Service));
        int code = 0;
        switch (name)
        {
            case "SetAVTransportURI":
                Requests++;
                string meta = command.Field("CurrentURIMetaData");
                if (meta != "")
                {
                    var didl = Upnp.Parse(meta);
                    LastTitle = didl.Descendants().First(e => e.Name.LocalName == "title").Value;
                    var resource = didl.Descendants().Single(e => e.Name.LocalName == "res");
                    Live = resource.Attribute("protocolInfo")!.Value.Contains("video/mp2t");
                    if (Live == (resource.Attribute("size") != null)) throw new Exception("Invalid DIDL size");
                    if (RejectMetadata) { code = 714; break; }
                }
                Video = command.Field("CurrentURI");
                if (!IPAddress.IsLoopback(IPAddress.Parse(new Uri(Video).Host))) throw new Exception("Non-local stream");
                Position = 0;
                break;
            case "Play":
                if (State != "PAUSED_PLAYBACK" && !Live)
                {
                    using var player = new HttpClient(new HttpClientHandler { UseProxy = false });
                    using var response = await player.GetAsync(Video);
                    response.EnsureSuccessStatusCode();
                    Download = await response.Content.ReadAsByteArrayAsync();
                }
                State = "PLAYING";
                if (AutoPlay) code = 701;
                break;
            case "Pause": State = "PAUSED_PLAYBACK"; break;
            case "Stop": Stops++; State = "STOPPED"; break;
            case "Seek":
                if (command.Field("Unit") != "REL_TIME") throw new Exception("Wrong seek mode");
                Position = Transport.Seconds(command.Field("Target")) ?? -1;
                break;
            case "GetTransportInfo": result.Add(new XElement("CurrentTransportState", State)); break;
            case "GetPositionInfo":
                result.Add(new XElement("TrackURI", Video), new XElement("RelTime", $"00:00:{Position:00}.000"),
                    new XElement("TrackDuration", "00:00:24"));
                break;
            default: throw new Exception(name);
        }
        if (code > 0) result = new XElement("Fault", new XElement("errorCode", code));
        await Send("<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body>" +
            result + "</s:Body></s:Envelope>", code > 0 ? 500 : 200);
    }

    public void Dispose()
    {
        stop.Cancel();
        ssdp.Close();
        listener.Stop();
        Task.WaitAll(new[] { udp, http }, 1500);
        if (Failure != null) throw new Exception(Failure);
    }
}
