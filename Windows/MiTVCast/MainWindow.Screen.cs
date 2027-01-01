using System.IO;
using System.Windows;

namespace MiTVCast;

public partial class MainWindow
{
    // IDs are scoped to their original computer. A disconnected peer never falls back to local files.
    private sealed class ScreenSession
    {
        internal readonly PeerDevice? Peer;
        internal readonly string Id;
        internal string? TV;
        internal IDisposable? Pin;
        internal int Command;
        internal bool Sending;
        internal int Misses;
        internal ScreenSession(PeerDevice? peer, string id) { Peer = peer; Id = id; }
    }

    private ScreenSession? screening, localStream;
    private bool startingMovie, screenPaused;

    private async void StartLibraryMovie(LibraryItem item, Renderer? tv)
    {
        if (startingMovie || (screening != null && screening.TV != tv?.IP) || shelfSource is not { } source ||
            desktopLibrary == null || lifetime.IsCancellationRequested) return;
        var peer = ShelfPeer;
        if (source.Kind == HomeDeviceKind.Peer && (peer == null || peer.RemoteAccess == PeerAccess.None))
        {
            LoadShelf();
            return;
        }
        var session = new ScreenSession(peer, item.Id) { TV = tv?.IP };
        int generation = InvalidateShelf();
        startingMovie = true;
        Shelf.IsEnabled = false;
        try
        {
            string title = item.Name.Substring(0, Math.Max(0, item.Name.LastIndexOf('.')));
            if (title.Length == 0) title = item.Name;
            if (tv == null)
            {
                if (peer == null) session.Pin = desktopLibrary.PinLocal(item.Id);
                var url = await desktopLibrary.PlayURLAsync(peer, item.Id);
                if (generation != browseVersion)
                {
                    await desktopLibrary.CloseAsync(peer, item.Id);
                    return;
                }
                localStream = session;
                ShowPage(Viewer);
                Viewer.PlayLocal(url, title, source.Name);
            }
            else
            {
                var preview = Shelf.PreviewFor(item.Id);
                var report = await desktopLibrary.CastAsync(peer, item.Id, tv);
                if (generation != browseVersion) return;
                if (!report.Active) throw new IOException("电视未开始播放，请确认设备和片源仍在线。");
                screening = session;
                ShowPage(Viewer);
                Viewer.ShowRemote(title, source.Name, tv.Name, preview);
                ApplyPlayback(report);
                RenderHomeState();
                _ = ObserveScreenAsync(session);
            }
        }
        catch (Exception ex)
        {
            if (generation != browseVersion) return;
            LoadShelf();
            Notice("无法开始播放", ex is IOException ? ex.Message : "请检查片源是否在线，并确认播放设备可用。");
        }
        finally
        {
            if (session != localStream) session.Pin?.Dispose();
            startingMovie = false;
            Shelf.IsEnabled = true;
            if (!lifetime.IsCancellationRequested) RefreshShelfIdentity();
        }
    }

    private async Task ObserveScreenAsync(ScreenSession session)
    {
        while (session == screening)
        {
            await Task.Delay(1100);
            if (session != screening || session.Sending || startingMovie) continue;
            int command = session.Command;
            try
            {
                var state = await desktopLibrary.ControlAsync(session.Peer, session.Id, "state");
                if (session != screening || command != session.Command || startingMovie) continue;
                session.Misses = 0;
                ApplyPlayback(state);
            }
            catch (Exception)
            {
                if (session != screening || command != session.Command || startingMovie || ++session.Misses < 3) continue;
                bool visible = Viewer.IsVisible;
                EndScreen();
                if (visible) Notice("已失去连接", "暂时无法确认播放状态，电视可能仍在播放。");
            }
        }
    }

    private async void ControlScreen(string action, int seconds = 0)
    {
        if (screening is not { Sending: false } session) return;
        ++session.Command;
        session.Sending = true;
        try
        {
            var state = await desktopLibrary.ControlAsync(session.Peer, session.Id, action, seconds);
            if (screening == session) ApplyPlayback(state);
        }
        catch (Exception)
        {
            if (screening == session && Viewer.IsVisible)
                Notice("操作未确认", "请检查播放设备和片源电脑是否在线，稍后重试。");
        }
        finally { session.Sending = false; }
    }

    private void ApplyPlayback(LibraryPlayback report)
    {
        if (!report.Active) { EndScreen(); return; }
        screenPaused = report.Paused;
        Viewer.UpdateRemote(report.Elapsed, report.Duration, screenPaused, true);
    }

    private void EndScreen()
    {
        screening = null;
        Viewer.Reset();
        if (Viewer.Visibility == Visibility.Visible) ViewerBack();
        RenderHomeState();
    }

    private void ReleaseStream()
    {
        var stream = localStream;
        localStream = null;
        stream?.Pin?.Dispose();
        if (stream != null) _ = desktopLibrary.CloseAsync(stream.Peer, stream.Id);
    }

    private void ViewerBack()
    {
        ReleaseStream();
        if (shelfSource == null && selectedTV == null) GoHome(this, new RoutedEventArgs());
        else
        {
            ShowPage(Shelf);
            if (shelfSource != null) LoadShelf();
            else ShowSources();
        }
    }

    private void CloseLibraryPages()
    {
        InvalidateShelf();
        screening = null;
        Viewer.Reset();
        ReleaseStream();
    }
}
