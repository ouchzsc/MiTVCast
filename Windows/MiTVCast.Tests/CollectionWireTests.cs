using System.IO;
using System.Net;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MiTVCast.Tests;

internal static class CollectionWireTests
{
    private static void Fields(Action<bool, string> check)
    {
        string id = Guid.NewGuid().ToString("D");
        LibraryItem Parse(string count, bool video = false)
        {
            string kind = video ? "\"folder\":false,\"size\":1" : "\"folder\":true,\"size\":0";
            string json = "{\"id\":\"\",\"offset\":0,\"total\":1,\"items\":[{\"id\":\"" + id +
                "\",\"name\":\"example\"," + kind + (count == "" ? "" : ",\"episodes\":" + count) + "}]}";
            return DesktopLibraryWire.ReadPage(Encoding.UTF8.GetBytes(json), "", 0).Items.Single();
        }
        bool Reject(string count, bool video = false)
        {
            try { Parse(count, video); return false; }
            catch (IOException) { return true; }
        }
        check(Parse("").Episodes == null && Parse("", true).Episodes == null && Parse("0").Episodes == 0 &&
            Parse("2147483647").Episodes == int.MaxValue, "MC2 distinguishes legacy folders, collections and series counts");
        check(new[] { "null", "false", "\"1\"", "1.0", "1e0", "-1", "2147483648", "[]", "{}" }.All(n => Reject(n)) &&
            Reject("0", true) && Reject("2", true), "MC2 rejects invalid episode types, ranges and episode counts on files");
    }

    internal static async Task RunAsync(string folder, Action<bool, string> check)
    {
        Fields(check);
        string dir = Path.Combine(Path.GetFullPath(folder), "collection-wire-" + Guid.NewGuid().ToString("N"));
        string root = Path.Combine(dir, "shared");
        Directory.CreateDirectory(Path.Combine(root, "Empty"));
        try
        {
            void AddFolder(string name, string first, string second)
            {
                string path = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
                foreach (var stem in new[] { first, second })
                    File.WriteAllBytes(Path.Combine(path, stem + ".mp4"), new byte[] { 1, 2 });
                var encoder = new JpegBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(32, 18, 96, 96, PixelFormats.Bgr24,
                    null, new byte[32 * 18 * 3], 32 * 3)));
                using var file = File.Create(Path.Combine(path, first + ".jpg"));
                encoder.Save(file);
            }
            AddFolder("Series", "S01E01", "S01E02");
            AddFolder("Collection", "A", "B");
            File.WriteAllBytes(Path.Combine(root, "Clip.mp4"), new byte[] { 1 });
            await TVAsync(dir, root, check);
            await DesktopAsync(dir, root, check);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task TVAsync(string dir, string root, Action<bool, string> check)
    {
        using var tv = new SocketTV();
        bool played = false;
        using var share = new FolderShare(Path.Combine(dir, "tv.json"), (_, _, _) => { played = true; return Task.CompletedTask; });
        share.Update(new[] { tv.Target });
        var json = new JavaScriptSerializer();
        foreach (var (capability, thumbnails) in new (object?, int)[] { (null, 1), ("1", 1), (1, 0), (1, 1) })
        {
            var hello = new Dictionary<string, object>
            {
                ["op"] = "hello", ["version"] = 1, ["receiverID"] = tv.ID, ["library"] = 1,
                ["libraries"] = 1, ["thumbnail"] = thumbnails
            };
            if (capability != null) hello["episodes"] = capability;
            var accept = tv.AcceptAsync(json.Serialize(hello));
            share.Start(root, tv.Target);
            using var channel = await accept;
            if (new TVMessage(await channel.ReadAsync()).Operation != "library") throw new IOException();

            async Task<Dictionary<string, Dictionary<string, object>>> Browse(string id)
            {
                string requestId = Guid.NewGuid().ToString("D");
                await channel.SendAsync(new { op = "browse", id, offset = 0, requestId });
                var page = json.Deserialize<Dictionary<string, object>>(await channel.ReadAsync());
                if ((string)page["op"] != "page" || (string)page["requestId"] != requestId) throw new IOException();
                return ((System.Collections.IList)page["items"]).Cast<Dictionary<string, object>>()
                    .ToDictionary(row => (string)row["name"]);
            }
            async Task<bool> HasCover(string id)
            {
                string requestId = Guid.NewGuid().ToString("D");
                await channel.SendAsync(new { op = "thumbnail", id, requestId });
                var reply = json.Deserialize<Dictionary<string, object>>(await channel.ReadAsync());
                if (reply.Count != 4 || (string)reply["op"] != "thumbnail" || (string)reply["id"] != id ||
                    (string)reply["requestId"] != requestId) throw new IOException();
                var data = Convert.FromBase64String((string)reply["data"]);
                if (data.Length == 0) return false;
                if (data.Length is <= 2 or > 24576 || data[0] != 0xff || data[1] != 0xd8) throw new IOException();
                return true;
            }

            var rows = await Browse("");
            string series = (string)rows["Series"]["id"];
            if (thumbnails == 0)
            {
                await channel.SendAsync(new { op = "thumbnail", id = series, requestId = Guid.NewGuid().ToString("D") });
                var denied = new TVMessage(await channel.ReadAsync());
                check((int)rows["Series"]["episodes"] == 2 && denied.Operation == "libraryError" &&
                    denied.Text("data") == null, "Episode metadata alone never enables thumbnail transfer");
            }
            else if (capability is int)
            {
                check((int)rows["Series"]["episodes"] == 2 && (int)rows["Collection"]["episodes"] == 0 &&
                    rows["Clip.mp4"].Count == 4 && rows["Empty"].Count == 4,
                    "TV opts into episode counts on eligible folders only");
                check(await HasCover(series) && await HasCover((string)rows["Collection"]["id"]) &&
                    !await HasCover((string)rows["Empty"]["id"]), "TV uses folder IDs for registered covers only");
                await channel.SendAsync(new { op = "select", id = series, requestId = Guid.NewGuid().ToString("D") });
                check(new TVMessage(await channel.ReadAsync()).Operation == "libraryError" && !played,
                    "A folder cover does not grant TV playback access");
                var children = await Browse(series);
                check(children.Values.All(row => row.Count == 4) && !await HasCover(series),
                    "Entering a series revokes thumbnail access for the previous TV page");
            }
            else check(rows.Values.All(row => row.Count == 4 && !row.ContainsKey("episodes")) && !await HasCover(series),
                "TV keeps legacy rows and folder thumbnail restrictions without numeric episodes capability");
            share.Stop();
        }
    }

    // Signed peer traffic stays in process. Metadata payloads use the production loopback transport.
    private sealed class Link : IPeerLink
    {
        public Link Other = null!;
        public event Action<byte[], IPAddress>? Received;
        public bool Ready { get; private set; }
        public void Stop() => Ready = false;
        public void Discover(byte[] packet) { Ready = true; Send(IPAddress.Loopback, packet); }
        public void Send(IPAddress address, byte[] packet)
        {
            if (Ready && Other.Ready && IPAddress.Loopback.Equals(address)) Other.Received?.Invoke(packet, address);
        }
    }

    private static byte[] Jpeg(int width)
    {
        int height = width * 9 / 16;
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24,
            null, new byte[width * height * 3], width * 3)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static bool Fits(byte[]? data, int width)
    {
        if (data == null || data.Length is <= 0 or > 64 * 1024) return false;
        using var stream = new MemoryStream(data, writable: false);
        var frame = new JpegBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
        return frame.PixelWidth == width && frame.PixelHeight == width * 9 / 16;
    }

    private static void DesktopArt(Action<bool, string> check)
    {
        static bool Refused(Action action)
        {
            try { action(); return false; }
            catch (IOException) { return true; }
        }
        var legacy = DesktopLibraryWire.ReadArt(DesktopLibraryWire.Art((Jpeg(384), 35)));
        check(Fits(legacy.Image, 384) && legacy.Duration == 35, "Desktop previews never enlarge legacy 384px JPEGs");

        // Pad a valid JPEG with a non-pixel trailer, and use a JSON encoder's optional slash escaping.
        var jpeg = Jpeg(768);
        byte[] full = jpeg.Concat(Enumerable.Repeat((byte)0xff, 64 * 1024 - jpeg.Length)).ToArray();
        var escaped = Encoding.UTF8.GetString(DesktopLibraryWire.Art((full, 91))).Replace("/", "\\/");
        var decoded = DesktopLibraryWire.ReadArt(Encoding.UTF8.GetBytes(escaped));
        check(escaped.Length > 128 * 1024 && Fits(decoded.Image, 768) && decoded.Image!.Length < full.Length &&
            decoded.Duration == 91, "Desktop art accepts an escaped 64 KiB payload and strips non-pixel data");
        var tooLarge = new byte[64 * 1024 + 1]; // Same Base64 length as exactly 64 KiB.
        var json = Encoding.UTF8.GetBytes("{\"duration\":1,\"image\":\"" + Convert.ToBase64String(tooLarge) + "\"}");
        check(Refused(() => DesktopLibraryWire.Art((tooLarge, 1))) && Refused(() => DesktopLibraryWire.ReadArt(json)) &&
            Refused(() => DesktopLibraryWire.ReadArt(Encoding.UTF8.GetBytes("{\"duration\":1,\"image\":\"?\"}"))) &&
            DesktopLibraryWire.ReadArt(DesktopLibraryWire.Art((new byte[] { 1, 2 }, 1))) == (null, 1),
            "Desktop art rejects oversized and malformed Base64, and never passes undecodable JPEG bytes through");
    }

    private static async Task DesktopAsync(string dir, string root, Action<bool, string> check)
    {
        DesktopArt(check);
        File.WriteAllBytes(Path.Combine(root, "Series", "S01E01.jpg"), Jpeg(1920));
        static async Task<bool> Denied(Func<Task> action)
        {
            try { await action(); return false; }
            catch (IOException) { return true; }
        }
        var a = new Link();
        var b = new Link { Other = a };
        a.Other = b;
        using var host = new PeerHost(Path.Combine(dir, "a.bin"), (_, _) => Task.FromResult(""), a);
        using var client = new PeerHost(Path.Combine(dir, "b.bin"), (_, _) => Task.FromResult(""), b);
        host.Restore();
        client.Restore();
        host.Discover();
        var window = new MainWindow(_ => Task.FromResult(Array.Empty<Renderer>()), Path.Combine(dir, "window.json"));
        try
        {
            using var source = new DesktopLibrary(window, host, Path.Combine(dir, "source.bin"));
            using var reader = new DesktopLibrary(window, client, Path.Combine(dir, "reader.bin"));
            source.Share(root);
            var peer = client.Devices.Single();
            var caller = host.Devices.Single();
            var page = await reader.PageAsync(peer, "", 0);
            var rows = page.Items.ToDictionary(i => i.Name);
            check(rows["Series"].Episodes == 2 && rows["Collection"].Episodes == 0 &&
                rows["Empty"].Episodes == null && rows["Clip.mp4"].Episodes == null,
                "MC2 preserves optional metadata across signed discovery and the page transfer");
            string id = rows["Series"].Id;
            var cover = await reader.PreviewAsync(peer, id);
            var local = await source.PageAsync(null, "", 0);
            string localId = local.Items.Single(i => i.Name == "Series").Id;
            var legacy = new LibraryPage(page.Id, page.Offset, page.Total, page.Items);
            check(!legacy.SupportsBackdrop && await reader.BackdropAsync(peer, legacy, id) == null &&
                !page.OffersBackdrop(rows["Empty"].Id), "skip HD for legacy peers and plain folders");
            check((await source.BackdropAsync(null, local, localId)) is { PixelWidth: 1920, PixelHeight: 1080 } &&
                (await reader.BackdropAsync(peer, page, id)) is { PixelWidth: 1920, PixelHeight: 1080, IsFrozen: true },
                "local and MC2 collection backdrops preserve full size in bounded raw JPEG transfers");
            await reader.PageAsync(peer, id, 0);
            check(await Denied(() => reader.BackdropAsync(peer, page, id)),
                "changing the remote page expires the old backdrop grant");
            string episode = (await source.PageAsync(null, localId, 0)).Items.First().Id;
            check(Fits((await source.PreviewAsync(null, localId)).Image, 768) &&
                Fits((await source.PreviewAsync(null, episode)).Image, 768) && Fits(cover.Image, 768),
                "Local videos, collection covers and signed peer previews retain 768 × 432 pixels");
            check(cover.Image is { Length: > 0 } && cover.Duration == 0 &&
                await Denied(() => reader.PlayURLAsync(peer, id)) && await Denied(() => source.PreviewAsync(null, id)),
                "MC2 folder art has zero duration, cannot play and is isolated to its signed session");
            await reader.PageAsync(peer, "", 0);
            host.Grant(caller, PeerAccess.None);
            check(await Denied(() => host.LibraryHandler!(caller.Id, IPAddress.Loopback, "backdrop," + id)) &&
                await Denied(() => host.LibraryHandler!(caller.Id, IPAddress.Loopback, "art," + id)),
                "Revoking peer access also revokes collection covers");
        }
        finally { window.Close(); }
    }
}
