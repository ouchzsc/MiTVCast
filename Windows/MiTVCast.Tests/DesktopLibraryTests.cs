using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;

namespace MiTVCast.Tests;

internal static class DesktopLibraryTests
{
    // MC2 discovery and permission checks remain real. Do not broadcast off the host.
    private sealed class Link : IPeerLink
    {
        public Link Other = null!;
        public event Action<byte[], IPAddress>? Received;
        public bool Ready { get; private set; }
        public void Stop() => Ready = false;
        public void Discover(byte[] packet) { Ready = true; Send(IPAddress.Loopback, packet); }
        public void Send(IPAddress address, byte[] packet)
        {
            if (Ready && Other.Ready && address.Equals(IPAddress.Loopback))
                Other.Received?.Invoke(packet, IPAddress.Loopback);
        }
    }

    private static bool Denied(Action action)
    {
        try { action(); }
        catch (IOException) { return true; }
        return false;
    }

    private static async Task<bool> DeniedAsync(Func<Task> action)
    {
        try { await action(); }
        catch (IOException) { return true; }
        return false;
    }

    internal static async Task RunAsync(string folder, Action<bool, string> check)
    {
        var sandbox = Path.Combine(Path.GetFullPath(folder), "desktop-library-" + Guid.NewGuid().ToString("N"));
        string shared = Path.Combine(sandbox, "共享视频"), television = Path.Combine(sandbox, "仅电视");
        // An open video pins every ancestor. Keep atomic profile replacements outside that chain.
        string profiles = Path.Combine(sandbox, "profiles");
        string settings = Path.Combine(profiles, "library.bin"), tvSettings = Path.Combine(profiles, "tv.json");
        Directory.CreateDirectory(profiles);
        Directory.CreateDirectory(shared);
        Directory.CreateDirectory(television);
        var movie = Path.Combine(shared, "示例.mp4");
        File.WriteAllBytes(movie, Enumerable.Range(0, 512).Select(i => (byte)i).ToArray());
        File.WriteAllText(Path.Combine(shared, "示例.torrent"), "not a desktop video");
        Directory.CreateDirectory(Path.Combine(shared, "子目录"));
        using var tv = new SocketTV();
        var first = new Link();
        var second = new Link { Other = first };
        first.Other = second;
        using var peers = new PeerHost(Path.Combine(profiles, "first.bin"), (_, _) => Task.FromResult(""), first);
        using var client = new PeerHost(Path.Combine(profiles, "second.bin"), (_, _) => Task.FromResult(""), second);
        peers.Restore();
        client.Restore();
        peers.Discover();
        var window = new MainWindow(_ => Task.FromResult(new[] { tv.Target }), tvSettings)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
            ShowActivated = false, ShowInTaskbar = false
        };
        try
        {
            window.Show();
            var connect = tv.AcceptAsync();
            window.Sharing.Start(television, tv.Target);
            using var initial = await connect;
            await initial.ReadAsync();
            window.Sharing.Pause();
            check(File.Exists(tvSettings) && window.Sharing.Root == television &&
                window.Sharing.ConnectedReceiver == null && !window.Sharing.Online, "pausing keeps the TV selection offline");
            connect = tv.AcceptAsync();
            window.Sharing.Resume();
            using var resumed = await connect;
            check(new TVMessage(await resumed.ReadAsync()).Text("name") == "仅电视", "resuming uses the verified TV folder");

            using var reader = new DesktopLibrary(window, client, Path.Combine(profiles, "reader.bin"));
            var source = client.Devices.Single();
            var caller = peers.Devices.Single();
            string id;
            using (var service = new DesktopLibrary(window, peers, settings))
            {
                check(service.Root == null && await DeniedAsync(() => service.PageAsync(null, "", 0)),
                    "a television-only share does not expose desktop files");
                check(await DeniedAsync(() => reader.PageAsync(source, "", 0)),
                    "signed control permission alone cannot open the TV-only library");
                string personal = Path.Combine(sandbox, "仅本机");
                Directory.CreateDirectory(personal);
                string privateFile = Path.Combine(personal, "仅本机播放.mp4");
                File.Copy(movie, privateFile);
                service.SelectLocalFolder(personal);
                string privateId = (await service.PageAsync(null, "", 0)).Items.Single().Id;
                using (service.PinLocal(privateId))
                    check((await service.PlayURLAsync(null, privateId)).LocalPath == privateFile &&
                        service.BrowseRoot == personal && service.Root == null && !File.Exists(settings) &&
                        window.Sharing.Root == television && await DeniedAsync(() => reader.PageAsync(source, "", 0)),
                        "a private local folder plays without creating a share or changing the TV folder");
                service.Share(shared);
                check(service.BrowseRoot == shared && await DeniedAsync(() => service.PlayURLAsync(null, privateId)),
                    "a new configured library retires the previous private selection");
                var page = await service.PageAsync(null, "", 0);
                var video = page.Items.Single(i => !i.Folder);
                id = video.Id;
                check(page.Total == 2 && video.Name == "示例.mp4" &&
                    (await service.PageAsync(null, page.Items.Single(i => i.Folder).Id, 0)).Total == 0 &&
                    (await service.PlayURLAsync(null, id)).LocalPath == movie,
                    "desktop folder browsing excludes torrent files and resolves local videos");
                check(await DeniedAsync(() => service.PlayURLAsync(null, movie)) &&
                    await DeniedAsync(() => peers.LibraryHandler!("unknown", IPAddress.Loopback, "list,-,0")),
                    "desktop service rejects paths and undiscovered callers");
                var bytes = DesktopLibraryWire.Page(page);
                var decoded = DesktopLibraryWire.ReadPage(bytes, "", 0);
                check(!Encoding.UTF8.GetString(bytes).Contains(shared) && decoded.Total == 2 &&
                    decoded.Items.Single(i => !i.Folder).Size == 512 && decoded.Items.Any(i => i.Id == id),
                    "desktop page preserves opaque IDs and sizes without sharing paths");
                check(Denied(() => DesktopLibraryWire.ReadPage(bytes, id, 0)) &&
                    Denied(() => DesktopLibraryWire.ReadPage(Encoding.UTF8.GetBytes(
                        "{\"id\":\"\",\"offset\":0,\"total\":1,\"items\":[]}"), "", 0)),
                    "reject inconsistent library pages");
                var state = LibraryPlayback.Parse("state,1,1,14,50");
                check(state.Paused && state.Elapsed == 14 && state.Encode() == "state,1,1,14,50" &&
                    Denied(() => LibraryPlayback.Parse("state,0,1,-1,3")) &&
                    DesktopLibraryWire.ReadArt(Encoding.UTF8.GetBytes("{\"duration\":29}")) == (null, 29),
                    "playback state and missing JPEG interoperate with Mac");
                var remote = await reader.PageAsync(source, "", 0);
                var remoteId = remote.Items.Single(i => !i.Folder).Id;
                service.SelectLocalFolder(personal);
                string freshPrivateId = (await service.PageAsync(null, "", 0)).Items.Single().Id;
                check(service.Root == shared && window.Sharing.Root == television &&
                    (await reader.PageAsync(source, "", 0)).Items.Single(i => !i.Folder).Id == remoteId &&
                    await DeniedAsync(() => reader.PlayURLAsync(source, freshPrivateId)),
                    "a different local folder never replaces the shared library or exposes private IDs");
                service.SelectLocalFolder(null);
                check((await service.PlayURLAsync(null, id)).LocalPath == movie &&
                    await DeniedAsync(() => service.PlayURLAsync(null, freshPrivateId)),
                    "returning to the shared library retires the temporary local folder");
                check(remoteId != id && await DeniedAsync(() => reader.PlayURLAsync(source, id)) &&
                    (await reader.PageAsync(source, remote.Items.Single(i => i.Folder).Id, 0)).Total == 0,
                    "signed browser isolates item IDs and navigates a subdirectory");
                var uri = await reader.PlayURLAsync(source, remoteId);
                using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
                check((await http.GetByteArrayAsync(uri)).SequenceEqual(File.ReadAllBytes(movie)),
                    "signed open streams only the chosen video");
                peers.Grant(caller, PeerAccess.None);
                bool closed = false;
                try { await http.GetByteArrayAsync(uri); }
                catch (HttpRequestException) { closed = true; }
                check(closed && await DeniedAsync(() => reader.PageAsync(source, "", 0)),
                    "revoking control closes the HTTP stream and denies new browsing");
                peers.Grant(caller, PeerAccess.Control);
                client.Discover();
                var fresh = await reader.PageAsync(source, "", 0);
                var freshId = fresh.Items.Single(i => !i.Folder).Id;
                var freshUrl = await reader.PlayURLAsync(source, freshId);
                check(source.RemoteAccess == PeerAccess.Control && freshId != remoteId &&
                    (await http.GetByteArrayAsync(freshUrl)).SequenceEqual(File.ReadAllBytes(movie)),
                    "regranting control lets the same client browse and stream a fresh selection");
                await reader.CloseAsync(source, freshId);
                check(await DeniedAsync(() => reader.PlayURLAsync(source, remoteId)),
                    "regranting control does not reactivate stale media IDs");
                var other = new Renderer("unavailable", "", "", IPAddress.Loopback,
                    new Uri("ws://127.0.0.2:18765/player"), "MiTVCast/1");
                check(await DeniedAsync(() => service.CastAsync(null, id, other)),
                    "casts must name an independently discovered TV");
                var accept = tv.AcceptAsync();
                var casting = service.CastAsync(null, id, tv.Target);
                using var player = await accept;
                var load = new TVMessage(await player.ReadAsync());
                string url = load.Text("url")!;
                check((await casting).Active && load.Operation == "load" && load.Text("title") == "示例",
                    "local selection casts through the integrated TV player");
                check((await http.GetByteArrayAsync(url)).SequenceEqual(File.ReadAllBytes(movie)), "TV receives the selected bytes");
                await player.SendAsync(new { op = "state", state = "PLAYING", elapsed = 1, duration = 24, url });
                for (int i = 0; i < 80 && (await service.ControlAsync(null, id, "state")).Duration != 24; i++)
                    await Task.Delay(50);
                check(!(await service.ControlAsync(null, Guid.NewGuid().ToString(), "stop")).Active &&
                    (await service.ControlAsync(null, id, "pause")).Paused &&
                    new TVMessage(await player.ReadAsync()).Operation == "pause",
                    "an unrelated selection cannot stop the current desktop cast");
                await service.ControlAsync(null, id, "resume");
                check(new TVMessage(await player.ReadAsync()).Operation == "play", "desktop cast resumes");
                await service.ControlAsync(null, id, "seek", 9);
                check(new TVMessage(await player.ReadAsync()).Number("seconds") == 9, "desktop cast seeks");
                check(!(await service.ControlAsync(null, id, "stop")).Active &&
                    new TVMessage(await player.ReadAsync()).Operation == "stop", "desktop cast stops");
            }
            using (var restored = new DesktopLibrary(window, peers, settings))
            {
                check(restored.Root == shared && await DeniedAsync(() => restored.PlayURLAsync(null, id)),
                    "restore checks folder identity and invalidates old IDs");
            }
            Directory.Move(shared, shared + "-old");
            Directory.CreateDirectory(shared);
            using (var replaced = new DesktopLibrary(window, peers, settings))
            {
                check(replaced.Root == null, "replacement at the saved path needs a new sharing decision");
                replaced.Stop();
                check(!File.Exists(settings) && window.Sharing.Root == television && File.Exists(tvSettings),
                    "ending desktop sharing leaves the TV-only share intact");
            }
        }
        finally
        {
            window.Close();
            Directory.Delete(sandbox, true);
        }
    }
}
