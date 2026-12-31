using System.IO;
using System.Net.Http;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace MiTVCast;

internal sealed class TransportError : IOException
{
    public int Code { get; }
    public bool RetryWithoutMetadata { get; }

    public TransportError(int fault, int http = 0) : base(http != 0 ?
        $"电视未接受请求（HTTP {http}），请重新搜索或更换接收服务。" : fault switch
        {
            701 => "电视当前无法执行该操作，请稍后再试。",
            710 or 711 => "电视无法跳转到该位置。",
            714 => "电视不支持这种视频格式，请尝试 MP4 文件。",
            716 or 739 => "电视无法读取视频，请检查防火墙和局域网连接。",
            _ => $"电视拒绝了操作（DLNA {fault}），请尝试其他接收服务。"
        })
    {
        Code = fault;
        RetryWithoutMetadata = fault is 402 or 501 or 600 or 601 or 714 || http is 400 or 415 or 500;
    }
}

internal sealed class Transport : IPlaybackControls
{
    private readonly Renderer tv;
    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace Didl = "urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Metadata = "urn:schemas-upnp-org:metadata-1-0/upnp/";

    public Transport(Renderer tv) => this.tv = tv;

    private static string Clock(int seconds) => $"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}";

    internal static int? Seconds(string text)
    {
        var parts = text.Split('.')[0].Split(':');
        if (parts.Length != 3 || !int.TryParse(parts[0], out int h) || h is < 0 or > 500000 ||
            !int.TryParse(parts[1], out int m) || m is < 0 or > 59 ||
            !int.TryParse(parts[2], out int s) || s is < 0 or > 59) return null;
        return h * 3600 + m * 60 + s;
    }

    public async Task CastAsync(VideoServer movie, int remaining, CancellationToken token)
    {
        string url = movie.Url.AbsoluteUri;
        var resource = new XElement(Didl + "res",
            new XAttribute("protocolInfo", $"http-get:*:{movie.Mime}:{movie.Features}"), url);
        if (!movie.Live) resource.SetAttributeValue("size", movie.Size);
        else if (remaining > 0) resource.SetAttributeValue("duration", Clock(remaining) + ".000");

        var metadata = new XElement(Didl + "DIDL-Lite", new XAttribute(XNamespace.Xmlns + "dc", Dc),
            new XAttribute(XNamespace.Xmlns + "upnp", Metadata),
            new XElement(Didl + "item", new XAttribute("id", "1"), new XAttribute("parentID", "0"),
                new XAttribute("restricted", "1"), new XElement(Dc + "title", movie.Title),
                new XElement(Metadata + "class", "object.item.videoItem"), resource));
        Task SetUri(string data) => CallAsync("SetAVTransportURI", token,
            new XElement("CurrentURI", url), new XElement("CurrentURIMetaData", data));

        try { await SetUri(metadata.ToString(SaveOptions.DisableFormatting)); }
        catch (TransportError error) when (error.RetryWithoutMetadata) { await SetUri(""); }
        try { await PlayAsync(token); }
        catch (TransportError error) when (error.Code == 701)
        {
            if (await StateAsync(token) != "PLAYING") throw;
        }
    }

    public Task PlayAsync(CancellationToken token) => CallAsync("Play", token, new XElement("Speed", 1));
    public Task PauseAsync(CancellationToken token) => CallAsync("Pause", token);
    public Task StopAsync(CancellationToken token) => CallAsync("Stop", token);
    public Task SeekAsync(int seconds, CancellationToken token) =>
        CallAsync("Seek", token, new XElement("Unit", "REL_TIME"), new XElement("Target", Clock(Math.Max(0, seconds))));

    public async Task<string> StateAsync(CancellationToken token)
    {
        var result = await CallAsync("GetTransportInfo", token);
        string state = result.Field("CurrentTransportState");
        return state.Length > 0 ? state.ToUpperInvariant() : throw new IOException("未收到电视的播放状态。");
    }

    public async Task<(int elapsed, int duration, string uri)> PositionAsync(CancellationToken token)
    {
        var result = await CallAsync("GetPositionInfo", token);
        string uri = result.Field("TrackURI");
        return (Seconds(result.Field("RelTime")) ?? Seconds(result.Field("AbsTime")) ?? 0,
            Seconds(result.Field("TrackDuration")) ?? 0, uri == "NOT_IMPLEMENTED" ? "" : uri);
    }

    private async Task<XElement> CallAsync(string action, CancellationToken token, params XElement[] args)
    {
        XNamespace service = tv.Service;
        var envelope = new XElement(Soap + "Envelope", new XAttribute(XNamespace.Xmlns + "s", Soap),
            new XAttribute(Soap + "encodingStyle", "http://schemas.xmlsoap.org/soap/encoding/"),
            new XElement(Soap + "Body", new XElement(service + action, new XAttribute(XNamespace.Xmlns + "u", service),
                new XElement("InstanceID", 0), args)));
        using var request = new HttpRequestMessage(HttpMethod.Post, tv.Control);
        request.Headers.Add("SOAPAction", $"\"{tv.Service}#{action}\"");
        request.Headers.ExpectContinue = false;
        request.Content = new StringContent("<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
            envelope.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "text/xml");
        try
        {
            using var response = await Upnp.Http.SendAsync(request, token).ConfigureAwait(false);
            string text = Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
            if (text.Length == 0 && response.IsSuccessStatusCode && !action.StartsWith("Get"))
                return new XElement("OK");
            XElement? reply = null;
            try { reply = Upnp.Parse(text).Children("Body").FirstOrDefault()?.Elements().FirstOrDefault(); }
            catch (XmlException) { }
            if (reply?.Name.LocalName == "Fault")
            {
                int.TryParse(reply.Descendants().FirstOrDefault(x => x.Name.LocalName == "errorCode")?.Value, out int code);
                throw new TransportError(code);
            }
            if (!response.IsSuccessStatusCode) throw new TransportError(0, (int)response.StatusCode);
            if (reply == null || reply.Name.LocalName != action + "Response")
                throw new IOException("电视返回的数据无法识别，请尝试其他接收服务。");
            return reply;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            token.ThrowIfCancellationRequested();
            throw new IOException("无法连接电视，请检查电视和电脑的局域网连接。", ex);
        }
    }
}
