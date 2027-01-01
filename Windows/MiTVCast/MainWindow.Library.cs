using System.IO;

namespace MiTVCast;

public partial class MainWindow
{
    private DesktopLibrary desktopLibrary = null!;
    private LibraryVideo? desktopSelection;

    // Resolve the renderer on this computer, never from an address or URL supplied
    // as a replacement for a discovered device's control endpoint.
    internal async Task<LibraryPlayback> CastSelectionAsync(LibraryVideo selection, string ip,
        Renderer? selected, CancellationToken token)
    {
        if (peerUpdating || lifetime.IsCancellationRequested || busy || dragging || inspecting != null)
            throw new PlaybackBusyException();
        var target = devices.FirstOrDefault(d => d.IP == ip && (selected == null || selected.Control == d.Control));
        if (target == null) throw new IOException("片源电脑没有发现这台电视，请确认电视在线。");
        token.ThrowIfCancellationRequested();
        // The confirmation applies to this TV only. Never interrupt a second TV.
        using var pin = selection.Pin();
        if (playback != null)
        {
            if (Target?.IP != ip) throw new IOException("片源电脑正在向另一台电视投屏。");
            await ControlAsync(p => p.StopAsync(), true);
            token.ThrowIfCancellationRequested();
            if (playback != null || busy || peerUpdating || lifetime.IsCancellationRequested)
                throw new PlaybackBusyException();
        }
        desktopSelection = selection;
        // A grant may be revoked while FFmpeg inspects the selection or the TV
        // is connecting. At that point the caller has no completed cast to close.
        using var revoked = token.Register(() => ReleaseSelection(selection));
        await PlayFromLibraryAsync(selection, target, token);
        token.ThrowIfCancellationRequested();
        if (selection != libraryMovie || playback == null) throw new PlaybackBusyException();
        return Snapshot(playback);
    }

    private static LibraryPlayback Snapshot(Playback current) =>
        new(true, current.State == PlaybackState.Paused, current.Elapsed, current.Duration);

    internal async Task<LibraryPlayback> ControlSelectionAsync(LibraryVideo selection, string action, int seconds)
    {
        var current = playback;
        if (current == null || selection != libraryMovie) return LibraryPlayback.Ended;
        if (action == "state") return Snapshot(current);
        if (busy || dragging || peerUpdating || lifetime.IsCancellationRequested) throw new PlaybackBusyException();
        if (action == "stop")
        {
            await ControlAsync(p => p.StopAsync(), true);
            return LibraryPlayback.Ended;
        }
        if (current.State is not (PlaybackState.Playing or PlaybackState.Paused)) throw new PlaybackBusyException();
        if (action == "seek")
        {
            if (current.Duration <= 0) throw new IOException("当前视频暂时无法跳转。");
            int position = Math.Min(seconds, current.Duration - 1);
            await ControlAsync(p => p.SeekAsync(position));
        }
        else if (action is "pause" or "resume")
        {
            if ((current.State == PlaybackState.Paused) != (action == "pause"))
                await ControlAsync(p => p.ToggleAsync());
        }
        else throw new IOException("不支持此播放操作。");
        if (current != playback || selection != libraryMovie) return LibraryPlayback.Ended;
        if (!string.IsNullOrEmpty(Warning.Text)) throw new IOException("电视未确认播放操作，请稍后重试。");
        if (action != "seek" && (current.State == PlaybackState.Paused) != (action == "pause"))
            throw new IOException("电视未确认播放状态。");
        return Snapshot(current);
    }

    // Only stop a cast that belongs to this particular share. An unrelated local
    // cast, even of the same file, has a different LibraryVideo instance.
    internal void ReleaseSelection(LibraryVideo? selection)
    {
        if (selection == null || selection != libraryMovie || lifetime.IsCancellationRequested) return;
        if (playback != null) Finish("共享已结束");
        Clear(this, new System.Windows.RoutedEventArgs());
    }
}
