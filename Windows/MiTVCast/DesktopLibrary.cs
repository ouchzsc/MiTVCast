using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Windows.Media.Imaging;

namespace MiTVCast;

// All session ownership changes and access checks run on the window dispatcher.
// Folder scans and video decoding run on workers, outside the dispatcher.
internal sealed partial class DesktopLibrary : IDisposable
{
    private readonly MainWindow window;
    private readonly PeerHost peers;
    private readonly string settings;
    private readonly SemaphoreSlim previews = new(3);
    private readonly SemaphoreSlim decoders = new(3);
    private readonly Dictionary<string, Session> readers = new();
    private Session? local;
    // A folder opened on this computer is an in-memory UI selection only.
    // ServeAsync and Reader always require the explicitly shared Local session.
    private Session? personal;
    private bool usingTvFolder;
    private Session OnDevice => personal ?? Local;
    internal string? BrowseRoot => personal?.Files.Root ?? Root;
    public string? Root => local?.Files.Root;
    internal bool HasReaders => readers.Values.Any(r => r.Streaming);
    internal IDisposable PinLocal(string id) => OnDevice.Files.Video(id).Pin();

    internal void SelectLocalFolder(string? path)
    {
        var previous = personal;
        personal = path == null ? null : new Session(new VideoLibrary(path));
        usingTvFolder = false;
        previous?.Close(window);
    }

    internal void UseLocalDefault(string? tvFolder)
    {
        // Discard a former TV fallback on a change, but keep a manually picked folder.
        if (usingTvFolder && BrowseRoot != tvFolder) SelectLocalFolder(null);
        if (BrowseRoot != null || tvFolder == null) return;
        SelectLocalFolder(tvFolder);
        usingTvFolder = true;
    }

    public DesktopLibrary(MainWindow window, PeerHost peers, string? settingsFile = null)
    {
        this.window = window;
        this.peers = peers;
        settings = settingsFile ?? Path.Combine(Path.GetDirectoryName(UpgradeProfile.SettingsFile)!, "desktop-library.bin");
        Restore();
        peers.LibraryHandler = ServeAsync;
        peers.Changed += CheckReaders;
        window.Closed += Closed;
    }

    private void Closed(object? sender, EventArgs args) => Dispose();

    public void Dispose()
    {
        window.Closed -= Closed;
        peers.Changed -= CheckReaders;
        peers.LibraryHandler = null;
        Reset();
    }

    // A folder selected for the TV alone is never implicitly shared with computers.
    public void Share(string path)
    {
        var files = new VideoLibrary(path);
        byte[] data = ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(files.RootIdentity + "\n" + files.Root),
            null, DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        string temp = settings + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, data);
            if (File.Exists(settings)) File.Replace(temp, settings, null);
            else File.Move(temp, settings);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        Reset();
        local = new Session(files);
    }

    private void Restore()
    {
        if (!File.Exists(settings)) return;
        try
        {
            if ((File.GetAttributes(settings) & FileAttributes.ReparsePoint) != 0 ||
                new FileInfo(settings).Length > 65536) return;
            var data = ProtectedData.Unprotect(File.ReadAllBytes(settings), null, DataProtectionScope.CurrentUser);
            var saved = System.Text.Encoding.UTF8.GetString(data).Split(new[] { '\n' }, 2);
            if (saved.Length != 2) return;
            var files = new VideoLibrary(saved[1]);
            if (files.RootIdentity == saved[0]) local = new Session(files);
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or UnauthorizedAccessException or ArgumentException)
        {
            // The directory may be on a disconnected drive. Never substitute another folder.
        }
    }

    public void Stop()
    {
        Reset();
        if (File.Exists(settings)) File.Delete(settings);
    }

    private void Reset()
    {
        SelectLocalFolder(null);
        var old = local;
        local = null;
        var sessions = readers.Values.ToArray();
        readers.Clear();
        foreach (var session in sessions) session.Close(window);
        old?.Close(window);
    }

    private Session Local => local ?? throw new IOException("请先在本机选择要共享的视频文件夹。");
    private static IOException Offline() => new("电脑已离线或权限已变更，请重新选择设备。");

    private void RequirePeer(PeerDevice peer, IPAddress address)
    {
        if (!peers.Enabled || !address.Equals(peer.Address) || peer.RemoteAccess == PeerAccess.None ||
            !peers.Devices.Contains(peer)) throw Offline();
    }

    private async Task<byte[]> RequestBytesAsync(PeerDevice peer, string request, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var address = peer.Address ?? throw Offline();
        string offer = await peers.LibraryRequestAsync(peer, request, token);
        token.ThrowIfCancellationRequested();
        RequirePeer(peer, address);
        byte[] result = await LibraryBlob.FetchAsync(offer, address, token);
        token.ThrowIfCancellationRequested();
        RequirePeer(peer, address);
        return result;
    }

    public async Task<LibraryPage> PageAsync(PeerDevice? peer, string folder, int offset)
    {
        if (peer == null) return await OnDevice.PageAsync(folder, offset);
        var request = FormattableString.Invariant($"list,{(folder == "" ? "-" : folder)},{offset}");
        return DesktopLibraryWire.ReadPage(await RequestBytesAsync(peer, request), folder, offset);
    }

    public async Task<(byte[]? Image, int Duration)> PreviewAsync(PeerDevice? peer, string id,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (peer == null) return await PreviewLocalAsync(OnDevice, id, token);
        await previews.WaitAsync(token);
        try
        {
            byte[] bytes = await RequestBytesAsync(peer, "art," + id, token);
            var preview = await Task.Run(() => DesktopLibraryWire.ReadArt(bytes), token);
            token.ThrowIfCancellationRequested();
            return preview;
        }
        finally { previews.Release(); }
    }

    public async Task<BitmapSource?> BackdropAsync(PeerDevice? peer, LibraryPage page, string id,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        // A legacy peer silently ignores unknown requests. Never probe it with one.
        if (!page.OffersBackdrop(id)) return null;
        await previews.WaitAsync(token);
        try
        {
            var bytes = peer == null ? await BackdropLocalAsync(OnDevice, id, token) :
                await RequestBytesAsync(peer, "backdrop," + id, token);
            var bitmap = await Task.Run(() => ThumbnailImage.Decode(bytes, ThumbnailProfile.Backdrop), token);
            token.ThrowIfCancellationRequested();
            return bitmap;
        }
        finally { previews.Release(); }
    }

    private async Task<byte[]?> BackdropLocalAsync(Session session, string id, CancellationToken pageToken = default)
    {
        using var linked = pageToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(session.Token, pageToken) : null;
        var token = linked?.Token ?? session.Token;
        var page = session.CurrentPage;
        if (page?.OffersBackdrop(id) != true) return null;
        await decoders.WaitAsync(token);
        try
        {
            if (page != session.CurrentPage) return null;
            var bytes = await Task.Run(() => session.Files.Thumbnail(id, token, ThumbnailProfile.Backdrop), token);
            token.ThrowIfCancellationRequested();
            return page == session.CurrentPage ? bytes : null;
        }
        finally { decoders.Release(); }
    }

    private async Task<(byte[]? Image, int Duration)> PreviewLocalAsync(Session session, string id,
        CancellationToken pageToken = default)
    {
        using var linked = pageToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(session.Token, pageToken) : null;
        var token = linked?.Token ?? session.Token;
        await decoders.WaitAsync(token);
        try
        {
            var result = await Task.Run(() =>
            {
                // Only the library may resolve a folder's representative. Its video ID and duration stay private.
                if (session.Files.IsCollection(id)) return (session.Files.Thumbnail(id, token, ThumbnailProfile.Desktop), 0);
                var video = session.Files.Video(id);
                using var pin = video.Pin();
                byte[]? jpeg = session.Files.Thumbnail(id, token, ThumbnailProfile.Desktop);
                var duration = MediaTools.Inspect(video.Path, token, metadataOnly: true).Duration;
                return (jpeg, duration);
            }, token);
            token.ThrowIfCancellationRequested();
            return result;
        }
        finally { decoders.Release(); }
    }

    public async Task<Uri> PlayURLAsync(PeerDevice? peer, string id)
    {
        if (peer == null) return new Uri(OnDevice.Files.Video(id).Path);
        var address = peer.Address ?? throw Offline();
        string offer = await peers.LibraryRequestAsync(peer, "open," + id);
        RequirePeer(peer, address);
        return LibraryBlob.StreamUrl(offer, address);
    }

    public async Task CloseAsync(PeerDevice? peer, string id)
    {
        if (peer == null) return;
        try { await peers.LibraryRequestAsync(peer, "close," + id); }
        catch (Exception) { /* Revocation and offline expiry also close the source's stream. */ }
    }

    public async Task<LibraryPlayback> CastAsync(PeerDevice? peer, string id, Renderer tv)
    {
        if (peer == null) return await OnDevice.CastAsync(window, id, tv.IP, tv);
        return LibraryPlayback.Parse(await peers.LibraryRequestAsync(peer, "cast," + id + "," + tv.IP));
    }

    public async Task<LibraryPlayback> ControlAsync(PeerDevice? peer, string id, string action, int seconds = 0)
    {
        if (action is not ("state" or "pause" or "resume" or "stop" or "seek") ||
            action == "seek" && seconds is < 0 or > 8640000) throw new IOException("无效的播放操作。");
        if (peer == null) return await OnDevice.ControlAsync(window, id, action, seconds);
        string request = action + "," + id + (action == "seek" ? "," + seconds.ToString(CultureInfo.InvariantCulture) : "");
        return LibraryPlayback.Parse(await peers.LibraryRequestAsync(peer, request));
    }
}
