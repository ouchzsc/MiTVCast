using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MiTVCast.Tests;

internal static class ThumbnailTests
{
    private const string Marker = "should-not-reach-the-tv";

    private static byte[] Picture(bool png, int width = 960, int height = 540, int noiseLevels = 0)
    {
        var pixels = new byte[width * height * 3];
        if (noiseLevels > 0)
        {
            new Random(42).NextBytes(pixels);
            for (int i = 0; i < pixels.Length; i++) pixels[i] = (byte)(pixels[i] * noiseLevels / 256);
        }
        else
            for (int i = 0; i < width * height; i++)
            {
                pixels[i * 3] = (byte)(i % width * 255 / width);
                pixels[i * 3 + 1] = (byte)(i / width * 255 / height);
            }
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null, pixels, width * 3);
        BitmapEncoder encoder = png ? new PngBitmapEncoder() : new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray().Concat(Encoding.ASCII.GetBytes(Marker)).ToArray();
    }

    private static (int Width, int Height) Dimensions(byte[]? bytes, int limit)
    {
        if (bytes == null || bytes.Length == 0 || bytes.Length > limit || Encoding.ASCII.GetString(bytes).Contains(Marker))
            throw new InvalidDataException("Expected a bounded JPEG without the original metadata");
        using var stream = new MemoryStream(bytes);
        var frame = new JpegBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
        return (frame.PixelWidth, frame.PixelHeight);
    }

    private static bool IsSmallJpeg(byte[] bytes) =>
        Dimensions(bytes, 24 * 1024) is { Width: > 0 and <= 384, Height: > 0 and <= 216 };

    private static void Profiles(string root, byte[] noise, Action<bool, string> check)
    {
        var library = new VideoLibrary(root);
        var items = library.Page("", 0, default).Items;
        foreach (string name in new[] { "film.mp4", "child" })
        {
            string id = items.Single(item => item.Name == name).Id;
            check(Dimensions(library.Thumbnail(id, default), 24 * 1024) == (384, 216) &&
                Dimensions(library.Thumbnail(id, default, ThumbnailProfile.TV), 24 * 1024) == (768, 432) &&
                Dimensions(library.Thumbnail(id, default, ThumbnailProfile.Desktop), 64 * 1024) == (768, 432),
                "video and collection previews honor the legacy TV, high-resolution TV and desktop profiles: " + name);
        }

        static (int Width, int Height) Size(byte[] png, ThumbnailProfile profile)
        {
            using var source = new MemoryStream(png);
            return Dimensions(ThumbnailImage.Cover(source, true, default, profile),
                ThumbnailImage.Limit(profile));
        }
        var small = Picture(true, 153, 90);
        foreach (var profile in new[] { ThumbnailProfile.Legacy, ThumbnailProfile.TV, ThumbnailProfile.Desktop, ThumbnailProfile.Backdrop })
            check(Size(small, profile) == (153, 90), "never upscale small covers: " + profile);
        check(Size(Picture(true, 540, 960), ThumbnailProfile.Desktop) == (243, 432) &&
            Size(Picture(true, 1536, 480), ThumbnailProfile.TV) == (768, 240),
            "portrait and ultrawide covers preserve their aspect ratio");
        const ThumbnailProfile hd = ThumbnailProfile.Backdrop;
        check(Size(Picture(true, 2560, 1440), hd) == (1920, 1080) && Size(Picture(true, 2400, 1000), hd) == (1920, 800),
            "HD background fits within 1920 x 1080 without stretching");
        var oversized = new byte[ThumbnailImage.MaxBackdropBytes + 1];
        Picture(false, 96, 54).CopyTo(oversized, 0);
        check(ThumbnailImage.Decode(oversized, hd) == null && ThumbnailImage.Decode(Picture(false, 1921, 400), hd) == null &&
            ThumbnailImage.Decode(Picture(false, 384, 1081), hd) == null &&
            ThumbnailImage.Decode(Picture(true, 64, 36), hd) == null &&
            ThumbnailImage.Decode(Picture(false, 1920, 1080), ThumbnailProfile.Desktop) == null,
            "HD decoder checks JPEG bytes, dimensions and profile before decoding pixels");
        using var detailed = new MemoryStream(noise);
        var large = ThumbnailImage.Cover(detailed, true, default, ThumbnailProfile.Desktop);
        check(large is { Length: > 24576 } && Dimensions(large, 64 * 1024) == (768, 432),
            "desktop keeps detail above the legacy TV payload limit");
        check(Size(noise, ThumbnailProfile.TV) is (384, 216) or (192, 108),
            "the same detailed cover falls back within the TV byte limit");
    }

    private static async Task<Dictionary<string, string>> BrowseAsync(SocketTV.Connection tv, string folder)
    {
        var requestId = Guid.NewGuid().ToString("D");
        await tv.SendAsync(new { op = "browse", id = folder, offset = 0, requestId });
        var json = await tv.ReadAsync();
        var page = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
        if ((string)page["op"] != "page" || (string)page["requestId"] != requestId)
            throw new Exception("Missing root page");
        return ((System.Collections.IList)page["items"]).Cast<Dictionary<string, object>>()
            .ToDictionary(item => (string)item["name"], item => (string)item["id"]);
    }

    private static async Task<byte[]> RequestAsync(SocketTV.Connection tv, string id)
    {
        var requestId = Guid.NewGuid().ToString("D");
        await tv.SendAsync(new { op = "thumbnail", id, requestId });
        var json = await tv.ReadAsync();
        var reply = new TVMessage(json);
        if (reply.Operation != "thumbnail" || reply.Text("id") != id || reply.Text("requestId") != requestId ||
            new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json).Count != 4)
            throw new Exception("Thumbnail response has the wrong fields or request ID");
        return Convert.FromBase64String(reply.Text("data")!);
    }

    private static async Task<byte[]> BackdropAsync(SocketTV.Connection tv, string id)
    {
        var requestId = Guid.NewGuid().ToString("D");
        await tv.SendAsync(new { op = "backdrop", id, requestId });
        using var output = new MemoryStream();
        int? total = null;
        do
        {
            var json = await tv.ReadAsync();
            var reply = new TVMessage(json);
            total ??= reply.Number("total");
            if (reply.Operation != "backdrop" || reply.Text("id") != id || reply.Text("requestId") != requestId ||
                reply.Number("offset") != output.Length || total is null or > 320 * 1024 || reply.Number("total") != total ||
                new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json).Count != 6)
                throw new InvalidDataException("Bad backdrop envelope");
            var chunk = Convert.FromBase64String(reply.Text("data")!);
            if (chunk.Length != Math.Min(24576, total.Value - output.Length))
                throw new InvalidDataException("Bad backdrop chunk length");
            output.Write(chunk, 0, chunk.Length);
        } while (output.Length < total.Value);
        return output.ToArray();
    }

    public static async Task RunAsync(string folder, bool audio, Action<bool, string> check)
    {
        string dir = Path.Combine(folder, "thumb-" + Guid.NewGuid().ToString("N"));
        string root = Path.Combine(dir, "shared");
        string sub = Path.Combine(root, "child");
        Directory.CreateDirectory(sub);
        using var tv = new SocketTV();
        using var share = new FolderShare(Path.Combine(dir, "share.json"), (_, _, _) => throw new Exception("Unexpected playback"));
        share.Update(new[] { tv.Target });
        try
        {
            byte[] jpg = Picture(false);
            byte[] png = Picture(true, 768, 432, noiseLevels: 64);
            foreach (string name in new[] { "film.mp4", "movie.mp4", "hidden.mp4", "alias.mp4", "missing.mp4", "private.TORRENT" })
                File.WriteAllBytes(Path.Combine(root, name), new byte[] { 1, 2 });
            File.WriteAllBytes(Path.Combine(root, "film.jpeg"), jpg);
            File.WriteAllBytes(Path.Combine(root, "movie.png"), png);
            File.WriteAllBytes(Path.Combine(root, "poster.jpg"), jpg);
            File.WriteAllBytes(Path.Combine(root, "hidden.jpg"), jpg);
            File.SetAttributes(Path.Combine(root, "hidden.jpg"), FileAttributes.Hidden);
            File.WriteAllBytes(Path.Combine(dir, "missing.jpg"), jpg);
            File.WriteAllBytes(Path.Combine(sub, "missing.jpg"), jpg);
            File.WriteAllBytes(Path.Combine(sub, "other S01E01.mp4"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(sub, "other S01E01.jpg"), jpg);
            bool linked = CreateHardLinkW(Path.Combine(root, "alias.jpg"), Path.Combine(dir, "missing.jpg"), IntPtr.Zero);

            Profiles(root, png, check);
            foreach (var capability in new[] { (libraries: 0, thumbnail: 1), (libraries: 1, thumbnail: 0), (libraries: 1, thumbnail: 1) })
            {
                var accept = tv.AcceptAsync(new JavaScriptSerializer().Serialize(new
                {
                    op = "hello", version = 1, receiverID = tv.ID, library = 1, torrent = 1,
                    capability.libraries, capability.thumbnail, backdrop = capability.thumbnail == 0 ? 1 : 0
                }));
                share.Start(root, tv.Target);
                using var channel = await accept;
                string json = await channel.ReadAsync();
                var hello = new TVMessage(json);
                bool supported = capability.libraries == 1 && capability.thumbnail == 1;
                check(hello.Operation == "library" && !json.Contains("backdrop") &&
                    (supported ? hello.Number("thumbnail") == 1 : !json.Contains("thumbnail")),
                    "thumbnail announcement requires both features");
                if (supported)
                {
                    var top = await BrowseAsync(channel, "");
                    check(top.Count == 6 && !top.ContainsKey("private.TORRENT") &&
                        (await RequestAsync(channel, top["child"])).Length == 0 &&
                        (await RequestAsync(channel, Guid.NewGuid().ToString("D"))).Length == 0,
                        "legacy TV cannot list sidecars or torrents or fetch folder art or unknown IDs");
                    check(Dimensions(await RequestAsync(channel, top["film.mp4"]), 24 * 1024) == (384, 216) &&
                        IsSmallJpeg(await RequestAsync(channel, top["movie.mp4"])), "JPEG and PNG covers re-encode to a bounded JPEG");
                    check((await RequestAsync(channel, top["missing.mp4"])).Length == 0 &&
                        (await RequestAsync(channel, top["hidden.mp4"])).Length == 0 &&
                        (!linked || (await RequestAsync(channel, top["alias.mp4"])).Length == 0),
                        "no unrelated, hidden, linked or outside covers");
                    File.Delete(Path.Combine(root, "movie.png"));
                    File.WriteAllBytes(Path.Combine(root, "movie.jpg"), new byte[] { 1, 2 });
                    check((await RequestAsync(channel, top["movie.mp4"])).Length == 0, "invalid covers give empty thumbnails");
                    var episodes = await BrowseAsync(channel, top["child"]);
                    check(episodes.Count == 1 && IsSmallJpeg(await RequestAsync(channel, episodes["other S01E01.mp4"])),
                        "legacy TV can fetch visible episode art after entering the folder");
                    check((await RequestAsync(channel, top["film.mp4"])).Length == 0, "old page IDs cannot fetch covers");
                }
                share.Stop();
            }
            var hd = tv.AcceptAsync(new JavaScriptSerializer().Serialize(new
            {
                op = "hello", version = 1, receiverID = tv.ID, library = 1, libraries = 1, thumbnail = 1, episodes = 1
            }));
            share.Start(root, tv.Target);
            using (var channel = await hd)
            {
                check(!(await channel.ReadAsync()).Contains("backdrop"), "older TV greetings keep the exact announcement shape");
                var top = await BrowseAsync(channel, "");
                await channel.SendAsync(new { op = "backdrop", id = top["film.mp4"], requestId = Guid.NewGuid().ToString("D") });
                check(new TVMessage(await channel.ReadAsync()).Operation == "libraryError", "unnegotiated TV cannot request backdrops");
                check(Dimensions(await RequestAsync(channel, top["film.mp4"]), 24 * 1024) == (768, 432) &&
                    Dimensions(await RequestAsync(channel, top["child"]), 24 * 1024) == (768, 432),
                    "episode-aware TV receives larger movie and folder covers within its original byte limit");
            }
            share.Stop();
            File.WriteAllBytes(Path.Combine(root, "film.jpeg"), Picture(false, 1920, 1080));
            var backdrop = tv.AcceptAsync(new JavaScriptSerializer().Serialize(new
            {
                op = "hello", version = 1, receiverID = tv.ID, library = 1, libraries = 1,
                thumbnail = 1, episodes = 1, backdrop = 1
            }));
            share.Start(root, tv.Target);
            using (var channel = await backdrop)
            {
                check(new TVMessage(await channel.ReadAsync()).Number("backdrop") == 1, "TV opts into full-size backdrops");
                var top = await BrowseAsync(channel, "");
                var data = await BackdropAsync(channel, top["film.mp4"]);
                check(data.Length > 24576 && Dimensions(data, 320 * 1024) == (1920, 1080) &&
                    Dimensions(await RequestAsync(channel, top["film.mp4"]), 24576) == (768, 432),
                    "TV receives multi-frame HD and still has independent bounded grid images");
                check(Dimensions(await BackdropAsync(channel, top["child"]), 320 * 1024) == (960, 540) &&
                    (await BackdropAsync(channel, Guid.NewGuid().ToString("D"))).Length == 0,
                    "HD respects the collection representative and requires a visible ID");
                await BrowseAsync(channel, top["child"]);
                check((await BackdropAsync(channel, top["film.mp4"])).Length == 0,
                    "HD requests from a prior TV page receive an empty frame");
            }
            share.Stop();
            if (audio)
            {
                using var source = VideoServer.Open(Path.Combine(folder, "sample.mp4"));
                using var frame = MediaTools.Thumbnail(source, ".mp4", CancellationToken.None);
                check(frame != null && IsSmallJpeg(ThumbnailImage.Cover(frame, false, CancellationToken.None)!),
                    "local synthetic MP4 thumbnail through FFmpeg pipes");
                source.Position = 0;
                using var large = MediaTools.Thumbnail(source, ".mp4", default, ThumbnailProfile.Desktop);
                check(large != null && Dimensions(large.ToArray(), 512 * 1024) == (640, 360) &&
                    Dimensions(ThumbnailImage.Cover(large, false, default, ThumbnailProfile.Desktop), 64 * 1024) == (640, 360),
                    "high-resolution FFmpeg preview preserves the 640x360 sample without upscaling");
            }
        }
        finally
        {
            share.Stop();
            Directory.Delete(dir, true);
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLinkW(string name, string existing, IntPtr security);
}
