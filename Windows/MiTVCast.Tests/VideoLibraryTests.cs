using System.Diagnostics;
using System.IO;

namespace MiTVCast.Tests;

internal static class VideoLibraryTests
{
    private static bool Denied(Action action)
    {
        try { action(); }
        catch (IOException error) { return !error.Message.Contains(@"\"); }
        return false;
    }

    public static void Run(string temporaryFolder, Action<bool, string> check)
    {
        var token = CancellationToken.None;
        var workspace = Path.GetFullPath(temporaryFolder);
        var sandbox = Path.Combine(workspace, "library-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(sandbox, "shared");
        var series = Path.Combine(root, "科幻 2026");
        var movie = Path.Combine(series, "第一集.mov");
        var elsewhere = Path.Combine(sandbox, "elsewhere");
        var link = Path.Combine(root, "link");
        Directory.CreateDirectory(series);
        Directory.CreateDirectory(elsewhere);
        try
        {
            foreach (var name in new[] { "第10集.MP4", "第2集.mkv", "字幕.srt", ".private.mov", "folder.lnk", "hidden.mp4" })
                File.WriteAllBytes(Path.Combine(root, name), new byte[] { 1 });
            File.SetAttributes(Path.Combine(root, "hidden.mp4"), FileAttributes.Hidden);
            File.WriteAllBytes(Path.Combine(root, "empty.avi"), Array.Empty<byte>());
            File.WriteAllBytes(movie, new byte[] { 1, 2, 3 });
            var torrent = Path.Combine(root, "节目.TORRENT");
            var bytes = new byte[] { 0, 1, 255 };
            File.WriteAllBytes(torrent, bytes);
            File.WriteAllBytes(Path.Combine(root, ".private.torrent"), bytes);
            File.WriteAllBytes(Path.Combine(root, "empty.torrent"), Array.Empty<byte>());
            using (var file = File.Create(Path.Combine(root, "max.torrent"))) file.SetLength(VideoLibrary.MaxTorrentSize);
            using (var file = File.Create(Path.Combine(root, "huge.torrent"))) file.SetLength(VideoLibrary.MaxTorrentSize + 1);
            var library = new VideoLibrary(root);
            var page = library.Page("", 0, token);
            check(page.Items.Select(i => i.Name).SequenceEqual(new[] { "科幻 2026", "第2集.mkv", "第10集.MP4" }) &&
                page.Items.All(i => Guid.TryParseExact(i.Id, "D", out _)), "library filters, natural order and opaque IDs");
            var directoryId = page.Items[0].Id;
            var child = library.Page(directoryId, 0, token).Items.Single();
            var video = library.Video(child.Id);
            check(page.Items[0].Folder && child.Size == 3 && !child.Folder && child.Name == "第一集.mov" && movie == video.Path &&
                library.Page(directoryId, 0, token).Items.Single().Id == child.Id, "subfolder browse and stable IDs");
            var reopened = new VideoLibrary(root);
            check(reopened.RootIdentity == library.RootIdentity && Denied(() => reopened.Video(child.Id)),
                "root identity persists but old session IDs expire");
            check(new[] { "..", "../x.mp4", movie, Guid.NewGuid().ToString(), child.Id }.All(id =>
                Denied(() => library.Page(id, 0, token))) && Denied(() => library.Video(directoryId)) &&
                Denied(() => library.Video(movie)), "reject forged paths, unknown IDs and wrong item kinds");

            var withTorrents = library.Page("", 0, token, includeTorrents: true);
            var metadata = withTorrents.Items.Single(i => i.Name == "节目.TORRENT");
            var max = withTorrents.Items.Single(i => i.Name == "max.torrent");
            check(withTorrents.Total == page.Total + 2 && !metadata.Folder && metadata.Size == bytes.Length &&
                library.ReadTorrent(metadata.Id, token).SequenceEqual(bytes) &&
                library.ReadTorrent(max.Id, token).Length == 4 * 1024 * 1024,
                "torrent visibility, nonempty metadata and inclusive size limit");
            check(Denied(() => library.Video(metadata.Id)) && Denied(() => reopened.ReadTorrent(metadata.Id, token)) &&
                new[] { torrent, child.Id, directoryId, Guid.NewGuid().ToString() }.All(id =>
                    Denied(() => library.ReadTorrent(id, token))), "only listed torrent IDs can return metadata");
            File.Move(torrent, Path.Combine(elsewhere, "节目.TORRENT"));
            File.WriteAllBytes(torrent, bytes);
            check(Denied(() => library.ReadTorrent(metadata.Id, token)) && Denied(() => library.Thumbnail(metadata.Id, token)),
                "refuse a same-size torrent replacement for metadata and thumbnails");

            string originalId;
            using (video.Pin())
            using (var source = VideoServer.Open(movie))
            using (var other = VideoServer.Open(Path.Combine(root, "第10集.MP4")))
            {
                video.Validate(source);
                originalId = LibraryEntry.MediaId(source);
                check(Denied(() => video.Validate(other)), "validate the actual file handle before streaming");
            }
            var originalTime = File.GetLastWriteTimeUtc(movie);
            File.SetLastWriteTimeUtc(movie, originalTime.AddMilliseconds(100));
            using (var changed = VideoServer.Open(movie))
                check(LibraryEntry.MediaId(changed) != originalId, "subsecond modification changes playback identity");
            File.SetLastWriteTimeUtc(movie, originalTime);
            using (var reopenedFile = VideoServer.Open(movie))
                check(LibraryEntry.MediaId(reopenedFile) == originalId, "identity is stable across file handles");
            File.Move(movie, Path.Combine(elsewhere, "第一集.mov"));
            File.WriteAllBytes(movie, new byte[] { 1, 2, 3 });
            File.SetLastWriteTimeUtc(movie, originalTime);
            using (var replaced = VideoServer.Open(movie))
                check(Denied(() => library.Video(child.Id)) && Denied(() => video.Validate(replaced)) &&
                    LibraryEntry.MediaId(replaced) != originalId, "same-size replacement never inherits playback position");
            var updated = library.Page(directoryId, 0, token).Items.Single();
            check(updated.Id != child.Id && Denied(() => library.Video(child.Id)), "replacement receives a new ID");

            Directory.Move(series, link);
            var beforeSwap = library.Page("", 0, token).Items.Single(i => i.Name == "link");
            var linkedMovie = library.Page(beforeSwap.Id, 0, token).Items.Single();
            File.WriteAllBytes(Path.Combine(link, "test.torrent"), bytes);
            var linkedTorrent = library.Page(beforeSwap.Id, 0, token, true).Items.Single(i => i.Name == "test.torrent");
            Directory.Move(link, Path.Combine(sandbox, "moved"));
            // Constant arguments, no shell interpolation of user-provided paths. A junction requires no admin rights.
            var command = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                @"/d /c mklink /J shared\link moved")
            {
                WorkingDirectory = sandbox, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
            };
            using (var process = Process.Start(command) ?? throw new IOException("Unable to start junction test"))
            {
                process.WaitForExit();
                if (process.ExitCode != 0) throw new IOException("Unable to create the test junction");
            }
            check(library.Page("", 0, token).Items.All(i => i.Name != "link") &&
                Denied(() => library.Page(beforeSwap.Id, 0, token)) && Denied(() => library.Video(linkedMovie.Id)) &&
                Denied(() => library.ReadTorrent(linkedTorrent.Id, token)) &&
                Denied(() => library.Thumbnail(linkedMovie.Id, token)) &&
                Denied(() => new VideoLibrary(link)), "reject a junction even when it points back to the original folder");
            Directory.Delete(link);

            Directory.Move(root, Path.Combine(sandbox, "previous"));
            Directory.CreateDirectory(root);
            var next = new VideoLibrary(root);
            check(next.RootIdentity != library.RootIdentity && Denied(() => library.Page("", 0, token)),
                "refuse replaced share root");
            for (int i = 1; i <= 35; i++) File.WriteAllBytes(Path.Combine(root, $"clip{i}.mp4"), new byte[] { 1 });
            var first = next.Page("", 0, token);
            var last = next.Page("", 32, token);
            check(first.Items.Count == 32 && first.Total == 35 && last.Offset == 32 &&
                last.Items.Select(i => i.Name).SequenceEqual(new[] { "clip33.mp4", "clip34.mp4", "clip35.mp4" }),
                "library pages contain at most 32 naturally sorted videos");
            foreach (var item in last.Items) File.Delete(Path.Combine(root, item.Name));
            var refresh = next.Page("", 32, token);
            check(refresh.Offset == 0 && refresh.Total == 32 && Denied(() => next.Page("", 1, token)) &&
                Denied(() => next.Page("", -1, token)), "clamp a removed page and reject malformed offsets");
            try { next.Page("", 0, new CancellationToken(true)); throw new Exception("Cancellation ignored"); }
            catch (OperationCanceledException) { check(true, "cancel directory scans on disconnect"); }
        }
        finally
        {
            if (Directory.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0)
                Directory.Delete(link);
            if (Path.GetDirectoryName(sandbox) == workspace) Directory.Delete(sandbox, true);
        }
    }
}
