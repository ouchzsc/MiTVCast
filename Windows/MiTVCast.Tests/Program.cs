using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;

namespace MiTVCast.Tests;

internal static class Program
{
    private static readonly CancellationToken Token = CancellationToken.None;
    private static readonly HttpClient Client = new(new HttpClientHandler { UseProxy = false });
    private static int checks;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--discover") return DiscoverAsync().GetAwaiter().GetResult();
        if (args.Length == 0) return 1;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            try
            {
                await RunAsync(args[0], args.Contains("--audio"));
                Console.WriteLine($"PASS: {checks} checks");
                app.Shutdown(0);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                app.Shutdown(1);
            }
        };
        return app.Run();
    }

    private static async Task<int> DiscoverAsync()
    {
        var renderers = await Discovery.SearchAllAsync(Token);
        foreach (var tv in renderers)
        {
            string state;
            try
            {
                if (tv.IsReceiver)
                {
                    using var timeout = new CancellationTokenSource(7000);
                    using var socket = new ReceiverSocket(false);
                    await socket.ConnectAsync(tv, timeout.Token);
                    var report = await socket.ReadAsync(timeout.Token);
                    state = $"protocol=1 library={socket.SupportsLibrary} {report.Text("state")} idle={report.Text("url") == ""}";
                }
                else state = await new Transport(tv).StateAsync(Token);
            }
            catch (Exception e) { state = e.Message; }
            Console.WriteLine($"{tv.Name}  {tv.Model}  {tv.IP}  via {tv.LocalIP}  {state}");
        }
        Console.WriteLine($"Found {renderers.Length} renderer(s).");
        return renderers.Length == 0 ? 2 : 0;
    }

    private static void Check(bool pass, string description)
    {
        if (!pass) throw new Exception(description);
        checks++;
        Console.WriteLine("OK  " + description);
    }

    private static async Task RunAsync(string folder, bool audio)
    {
        ReceiverBrowserTests.Run(Check);
        LocalDeviceNameTests.Run(folder, Check);
        PeerPacketTests.Run(Check);
        PeerInheritanceTests.Run(Check);
        DesktopAdapterTests.Run(Check);
        DesktopAutoSizeTests.Run(Check);
        await DesktopResizeTests.RunAsync(Check);
        DesktopEncodingTests.Run(Check);
        DesktopVideoTests.Run(Check);
        DesktopNetworkTests.Run(Check);
        UpgradeContextTests.Run(Check);
        UpgradeProfileTests.Run(folder, Check);
        DesktopWireTests.Run(Check);
        await PeerHostTests.RunAsync(folder, Check);
        await PeerLibraryTests.RunAsync(folder, Check);
        await DesktopLibraryTests.RunAsync(folder, Check);
        await LibraryBlobTests.RunAsync(Check);
        PeerReleaseTests.Run();
        VideoLibraryTests.Run(folder, Check);
        EmbeddedSubtitleTests.Run(folder, Check);
        using var receiver = new Receiver();
        var loopback = IPAddress.Loopback;
        var addresses = new[] { (IPAddress.Parse("127.0.0.2"), IPAddress.Parse("255.0.0.0")) };
        var devices = await Discovery.SearchAsync(addresses, receiver.Destination, Token);
        Check(receiver.SearchRounds == 3 && devices.Length > 0, "retry when both initial SSDP rounds are lost");
        Check(devices.Length == 2 && devices[0].Label == "小米原生 DLNA" &&
            devices[0].Control.AbsolutePath == "/device/control", "UDP SSDP, quoted UTF-8 XML, relative control URL, native preference");
        Check(Renderer.Preferred(devices.Take(1), devices[1]) == null, "no silent service switch");
        Check(Discovery.Location("HTTP/1.1 200 OK\r\nLocation: http://192.0.2.1/test", loopback) == null, "reject foreign SSDP location");
        var invalid = "<root>" + Receiver.Device("xx", "TV", "//192.0.2.2/test") + "</root>";
        Check(!Discovery.ParseDevices(invalid, receiver.Description, loopback).Any(), "reject external control URL");
        try { Upnp.Parse("<!DOCTYPE root><root/>"); throw new Exception("Accepted DTD"); }
        catch (XmlException) { Check(true, "reject XML DTD"); }

        // Use 127.0.0.1 for both ends of the media transfer, independently of loopback routing on this host.
        devices = devices.Select(d => new Renderer(d.Name, d.Manufacturer, d.Model, loopback, d.Control, d.Service)).ToArray();
        var tv = devices[0];
        var path = Path.Combine(folder, "投屏 & 测试.mp4");
        Check(MediaTools.Available == audio, "helper matches the selected package");
        if (audio)
        {
            var sample = MediaTools.Inspect(Path.Combine(folder, "sample.mp4"), Token);
            Check(sample.Image != null && sample.Duration == 5 && sample.Codec == "", "5-second packaged silent sample decodes");
            File.Copy(Path.Combine(folder, "test-ac3.mp4"), path, true);
        }
        else File.WriteAllBytes(path, Enumerable.Range(0, 100000).Select(i => (byte)i).ToArray());
        var data = File.ReadAllBytes(path);
        DevicePanelTests.Run(Check);
        HomeDeviceTests.Run(Check);
        CatalogTests.Run(folder, Check);
        YearOrderTests.Run(folder, Check);
        await OnlineFeedTests.RunAsync(Check);
        await CinemaCatalogTests.RunAsync(Check);
        await VodShareTests.RunAsync(folder, Check);
        OnlineImportTests.Run(folder, Check);
        await OnlineAvailabilityTests.RunAsync(Check);
        await OnlineCastTests.RunAsync(Check);
        OnlinePlayerTests.Run(Check);
        await OnlineShelfTests.RunAsync(folder, Check);
        await CinemaShelfTests.RunAsync(folder, Check);
        await CinemaRelayTests.RunAsync(folder, Check);
        await OnlineCastShelfTests.RunAsync(folder, Check);
        await CollectionWireTests.RunAsync(folder, Check);
        DeviceSettingsTests.Run(folder, Check);
        LibraryShelfTests.Run(folder, Check);
        PlaybackSurfaceTests.Run(Check);
        if (audio)
        {
            await PlaybackSurfaceTests.RunSampleAsync(folder, Check);
            await ShelfFlowTests.RunAsync(folder, Check);
        }
        DeviceHomeTests.Run(folder, Check);
        await StartupIntroTests.RunAsync(folder, Check);
        await PlayerTests.RunAsync(path, Check);
        await ThumbnailTests.RunAsync(folder, audio, Check);
        await SharingTests.RunAsync(folder, path, tv, audio, Check);
        await TestServerAsync(path, data, tv);
        var monitor = new PlaybackMonitor(receiver.Description);
        Check(monitor.Observe("STOPPED", null, 1, 0) == PlaybackState.Loading &&
            monitor.Observe("PLAYING", null, 19, 0) == PlaybackState.NoData, "startup STOPPED and missing TV data");
        Check(monitor.Observe("PLAYING", null, 20, 1) == PlaybackState.Playing &&
            monitor.Observe("PLAYING", "changed", 21, 1) == PlaybackState.Replaced, "detect replacement content");
        Check(monitor.Observe(null, null, 22, 1) == PlaybackState.Loading &&
            monitor.Observe(null, null, 53, 1) == PlaybackState.Disconnected, "lost contact timeout");

        receiver.RejectMetadata = receiver.AutoPlay = true;
        await TestWindowAsync(folder, path, data, devices, receiver, audio);
        receiver.RejectMetadata = receiver.AutoPlay = false;
        if (audio) await TestAudioAsync(folder, path, tv, receiver);
        Check(receiver.Failure == null, "loopback renderer completed without errors");
    }

    private static async Task TestServerAsync(string path, byte[] data, Renderer tv)
    {
        Uri url;
        using (var server = new VideoServer(path, tv))
        {
            url = server.Url;
            using var head = await Client.SendAsync(new HttpRequestMessage(HttpMethod.Head, url));
            Check(head.Content.Headers.ContentLength == data.Length && head.Content.Headers.ContentType.MediaType == "video/mp4"
                && server.Bytes == 0, "HEAD reports length without reading movie");
            Check((await Client.GetAsync(new Uri(url, "/wrong"))).StatusCode == HttpStatusCode.NotFound, "random URL required");
            Check((await Client.PostAsync(url, new ByteArrayContent(Array.Empty<byte>()))).StatusCode == HttpStatusCode.MethodNotAllowed,
                "reject non-GET/HEAD methods");
            async Task<HttpResponseMessage> Range(string range)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("Range", "bytes=" + range);
                return await Client.SendAsync(request);
            }
            var parts = await Task.WhenAll(Range("3-41"), Range("-32"), Range($"{data.Length - 27}-"), Range("5-2"));
            Check(parts[0].StatusCode == HttpStatusCode.PartialContent &&
                (await parts[0].Content.ReadAsByteArrayAsync()).SequenceEqual(data.Skip(3).Take(39)) &&
                (await parts[1].Content.ReadAsByteArrayAsync()).SequenceEqual(data.Skip(data.Length - 32)) &&
                (await parts[2].Content.ReadAsByteArrayAsync()).SequenceEqual(data.Skip(data.Length - 27)),
                "concurrent byte ranges, suffix and open-ended");
            Check((int)parts[3].StatusCode == 416 && VideoServer.ByteRange("bytes=1-2,4-5", 8) == null &&
                VideoServer.ByteRange("bytes=-0", 8) == null, "invalid ranges");
            foreach (var part in parts) part.Dispose();
            Check(server.Bytes == 98, "sent byte accounting");
        }
        try { await Client.GetByteArrayAsync(url); throw new Exception("Port still open"); }
        catch (HttpRequestException) { Check(true, "stopped listener cannot be reused"); }
        var other = new Renderer("TV", "", "", IPAddress.Loopback, new Uri("http://127.0.0.2/control"), tv.Service);
        using var restricted = new VideoServer(path, other);
        try { await Client.GetByteArrayAsync(restricted.Url); throw new Exception("Unexpected source allowed"); }
        catch (HttpRequestException) { Check(true, "reject non-TV source IP"); }
    }

    private static void Capture(MainWindow window, string output)
    {
        window.UpdateLayout();
        var visual = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
        var image = new RenderTargetBitmap((int)visual.ActualWidth, (int)visual.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(output);
        png.Save(stream);
    }

    private static async Task TestWindowAsync(string folder, string path, byte[] data, Renderer[] devices, Receiver receiver, bool audio)
    {
        var window = new MainWindow(_ => Task.FromResult(devices), Path.Combine(folder, "test-no-share.json"))
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
            ShowInTaskbar = false, ShowActivated = false
        };
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        async Task Wait(Func<bool> predicate, string action)
        {
            var timer = Stopwatch.StartNew();
            while (!predicate() && timer.Elapsed.TotalSeconds < 10 && receiver.Failure == null) await Task.Delay(50);
            if (!predicate()) throw new Exception(action + " failed: " + window.Warning.Text + " " + receiver.Failure);
        }
        try
        {
            window.Show();
            await Wait(() => window.Services.Items.Count == 2, "populate services");
            Check(window.TVs.Items.Count == 1 && window.Services.SelectedIndex == 0 && !window.CastButton.IsEnabled,
                "WPF groups by TV and disables cast until selection");
            Capture(window, Path.Combine(folder, "window.png"));
            window.Services.SelectedIndex = 1;
            window.Services.SelectedIndex = 0;
            await window.LoadAsync(path);
            Check(window.CastButton.IsEnabled && receiver.Requests == 0, "selecting a movie does not start playback");
            if (audio)
            {
                Check(window.Poster.Source != null && window.Audio.IsChecked == true && window.Details.Text.Contains("00:24"),
                    "WPF preview, duration and AC-3 auto detection");
            }
            window.Audio.IsChecked = false;
            Click(window.CastButton);
            await Wait(() => window.PauseButton.IsEnabled, "begin playback");
            Check(receiver.LastTitle == "投屏 & 测试" && receiver.Requests == 2 && receiver.Download!.SequenceEqual(data),
                "nested XML title, metadata retry, Play 701 and exact video bytes");
            Capture(window, Path.Combine(folder, "playing.png"));
            Click(window.CastBack);
            Check(window.HomePage.IsVisible && window.ResumeCast.IsVisible && receiver.Stops == 0,
                "Device navigation keeps live playback and exposes its return action");
            Click(window.ResumeCast);
            Check(window.CastPage.IsVisible && window.PauseButton.IsEnabled && receiver.Stops == 0,
                "Return to the same active player without another start or stop");
            Click(window.PauseButton);
            await Wait(() => receiver.State == "PAUSED_PLAYBACK" && window.PauseButton.IsEnabled, "pause");
            Click(window.PauseButton);
            await Wait(() => receiver.State == "PLAYING" && window.PauseButton.IsEnabled, "resume");
            window.Timeline.Value = 8;
            await window.SeekAsync();
            Check(receiver.Position == 8, "pause, resume and REL_TIME seek");
            Click(window.StopButton);
            await Wait(() => window.CastButton.IsEnabled, "stop");
            Check(receiver.Stops == 1 && receiver.State == "STOPPED" && window.Warning.Text == "", "WPF stop and return to idle");
            using var exclusive = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            Check(exclusive.Length > 0, "file released after stop");
        }
        finally { window.Close(); }
    }

    private static async Task TestAudioAsync(string folder, string path, Renderer tv, Receiver receiver)
    {
        using var live = new Playback(tv, path, 24, 19);
        await live.StartAsync();
        // HttpClient can synthesize a zero Content-Length for a buffered, empty response.
        var url = new Uri(receiver.Video);
        using var probe = new TcpClient();
        await probe.ConnectAsync(url.Host, url.Port);
        using var socket = probe.GetStream();
        var request = Encoding.ASCII.GetBytes($"HEAD {url.AbsolutePath} HTTP/1.1\r\nHost: {url.Authority}\r\n\r\n");
        await socket.WriteAsync(request, 0, request.Length);
        using var reader = new StreamReader(socket);
        var headers = await reader.ReadToEndAsync();
        Check(receiver.Live && headers.Contains("Content-Type: video/mp2t") && headers.EndsWith("\r\n\r\n") &&
            !headers.Contains("Content-Length:") && live.Bytes == 0, "live HEAD has no file size");
        byte[] stream = await Client.GetByteArrayAsync(receiver.Video);
        Check(stream.Length > 188 && stream.Length % 188 == 0 && stream[0] == 0x47, "live transport stream starting at 19 seconds");
        string output = Path.Combine(folder, "output.ts");
        File.WriteAllBytes(output, stream);
        var info = MediaTools.Inspect(output, Token);
        Check(info.Codec == "AAC" && info.Duration is >= 4 and <= 6 && info.Image != null,
            $"FFmpeg decodes live video and sees AAC ({info.Codec}, {info.Duration}s)");
        await live.PollAsync();
        Check(live.State == PlaybackState.Playing && live.Estimated && live.Elapsed >= 19, "live position offset and estimated clock");
        await live.StopAsync();
        using var session = new VideoServer(path, tv, 0);
        using var response = await Client.GetAsync(session.Url, HttpCompletionOption.ResponseHeadersRead);
        using var input = await response.Content.ReadAsStreamAsync();
        var buffer = new byte[1024];
        Check(await input.ReadAsync(buffer, 0, buffer.Length) > 0, "stream opened before cancellation");
        session.Dispose();
        using var timeout = new CancellationTokenSource(3000);
        try { while (await input.ReadAsync(buffer, 0, buffer.Length, timeout.Token) > 0) { } }
        catch (IOException) { }
        Check(!timeout.IsCancellationRequested, "active transfer closed on stop");
    }
}
