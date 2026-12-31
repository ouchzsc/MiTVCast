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

    private static byte[] Picture(bool png)
    {
        var pixels = new byte[960 * 540 * 3];
        new Random(42).NextBytes(pixels);
        var bitmap = BitmapSource.Create(960, 540, 96, 96, PixelFormats.Bgr24, null, pixels, 960 * 3);
        BitmapEncoder encoder = png ? new PngBitmapEncoder() : new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray().Concat(Encoding.ASCII.GetBytes(Marker)).ToArray();
    }

    private static bool IsSmallJpeg(byte[] bytes)
    {
        if (bytes.Length is <= 0 or > 24576 || Encoding.ASCII.GetString(bytes).Contains(Marker)) return false;
        using var stream = new MemoryStream(bytes);
        var frame = new JpegBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
        return frame.PixelWidth is > 0 and <= 400 && frame.PixelHeight is > 0 and <= 240;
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
            byte[] png = Picture(true);
            foreach (string name in new[] { "film.mp4", "movie.torrent", "hidden.torrent", "alias.torrent", "missing.torrent" })
                File.WriteAllBytes(Path.Combine(root, name), new byte[] { 1, 2 });
            File.WriteAllBytes(Path.Combine(root, "film.jpeg"), jpg);
            File.WriteAllBytes(Path.Combine(root, "movie.png"), png);
            File.WriteAllBytes(Path.Combine(root, "poster.jpg"), jpg);
            File.WriteAllBytes(Path.Combine(root, "hidden.jpg"), jpg);
            File.SetAttributes(Path.Combine(root, "hidden.jpg"), FileAttributes.Hidden);
            File.WriteAllBytes(Path.Combine(dir, "missing.jpg"), jpg);
            File.WriteAllBytes(Path.Combine(sub, "missing.jpg"), jpg);
            File.WriteAllBytes(Path.Combine(sub, "other.torrent"), new byte[] { 1 });
            bool linked = CreateHardLinkW(Path.Combine(root, "alias.jpg"), Path.Combine(dir, "missing.jpg"), IntPtr.Zero);

            foreach (var capability in new[] { (libraries: 0, thumbnail: 1), (libraries: 1, thumbnail: 0), (libraries: 1, thumbnail: 1) })
            {
                var accept = tv.AcceptAsync(new JavaScriptSerializer().Serialize(new
                {
                    op = "hello", version = 1, receiverID = tv.ID, library = 1, torrent = 1,
                    capability.libraries, capability.thumbnail
                }));
                share.Start(root, tv.Target);
                using var channel = await accept;
                string json = await channel.ReadAsync();
                var hello = new TVMessage(json);
                bool supported = capability.libraries == 1 && capability.thumbnail == 1;
                check(hello.Operation == "library" && (supported ? hello.Number("thumbnail") == 1 : !json.Contains("thumbnail")),
                    "thumbnail announcement requires both features");
                if (supported)
                {
                    var top = await BrowseAsync(channel, "");
                    check(top.Count == 6 && (await RequestAsync(channel, top["child"])).Length == 0 &&
                        (await RequestAsync(channel, Guid.NewGuid().ToString("D"))).Length == 0,
                        "no image listing, directory or unissued ID access");
                    check(IsSmallJpeg(await RequestAsync(channel, top["film.mp4"])) &&
                        IsSmallJpeg(await RequestAsync(channel, top["movie.torrent"])), "JPEG and PNG covers re-encode to a bounded JPEG");
                    check((await RequestAsync(channel, top["missing.torrent"])).Length == 0 &&
                        (await RequestAsync(channel, top["hidden.torrent"])).Length == 0 &&
                        (!linked || (await RequestAsync(channel, top["alias.torrent"])).Length == 0),
                        "no unrelated, hidden, linked or outside covers");
                    File.Delete(Path.Combine(root, "movie.png"));
                    File.WriteAllBytes(Path.Combine(root, "movie.jpg"), new byte[] { 1, 2 });
                    check((await RequestAsync(channel, top["movie.torrent"])).Length == 0, "invalid covers give empty thumbnails");
                    await BrowseAsync(channel, top["child"]);
                    check((await RequestAsync(channel, top["film.mp4"])).Length == 0, "old page IDs cannot fetch covers");
                }
                share.Stop();
            }
            if (audio)
            {
                using var source = VideoServer.Open(Path.Combine(folder, "sample.mp4"));
                using var frame = MediaTools.Thumbnail(source, ".mp4", CancellationToken.None);
                check(frame != null && IsSmallJpeg(ThumbnailImage.Cover(frame, false, CancellationToken.None)!),
                    "local synthetic MP4 thumbnail through FFmpeg pipes");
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
