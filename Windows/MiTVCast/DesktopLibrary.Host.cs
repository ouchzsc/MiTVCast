using System.Globalization;
using System.IO;
using System.Net;

namespace MiTVCast;

internal sealed partial class DesktopLibrary
{
    // List calls start on the dispatcher, but their scans can finish in either order.
    // Invalidate immediately, including when the latest request subsequently fails.
    internal sealed class PageSelection
    {
        private long revision;
        internal LibraryPage? Current { get; private set; }

        internal async Task<LibraryPage> TrackAsync(Task<LibraryPage> scan, CancellationToken token)
        {
            long request = ++revision;
            Current = null;
            var page = await scan;
            token.ThrowIfCancellationRequested();
            if (request == revision) Current = page;
            return page;
        }
    }

    // ID tables, payloads and video streams are isolated per signed discovery identity.
    // A different peer cannot reuse IDs issued to the local UI or another peer.
    private sealed class Session
    {
        private readonly CancellationTokenSource lifetime = new();
        private readonly Queue<LibraryBlob> replies = new();
        private LibraryBlob? backdrop;
        private VideoServer? stream;
        private string? streamId;
        internal bool Streaming => stream != null;
        private LibraryVideo? casting;
        private string? castId;

        internal VideoLibrary Files { get; }
        internal CancellationToken Token { get; }
        internal IPAddress? Address { get; }
        internal int Pending;
        private readonly PageSelection pages = new();
        internal LibraryPage? CurrentPage => pages.Current;

        internal Session(VideoLibrary files, IPAddress? address = null)
        {
            Files = files;
            Address = address;
            Token = lifetime.Token;
        }

        internal Task<LibraryPage> PageAsync(string folder, int offset)
        {
            backdrop?.Dispose();
            backdrop = null;
            return pages.TrackAsync(Task.Run(() => Files.Page(folder, offset, Token), Token), Token);
        }

        internal string Offer(byte[] data)
        {
            var ip = Address!;
            var blob = new LibraryBlob(data, LibraryBlob.LocalIP(ip), ip);
            if (replies.Count >= VideoLibrary.PageSize) replies.Dequeue().Dispose();
            replies.Enqueue(blob);
            return blob.Offer;
        }

        internal string OfferBackdrop(byte[] jpeg)
        {
            var ip = Address!;
            backdrop?.Dispose();
            backdrop = new LibraryBlob(jpeg, LibraryBlob.LocalIP(ip), ip);
            return backdrop.Offer;
        }

        internal string Open(string id)
        {
            var video = Files.Video(id);
            var ip = Address!;
            var destination = new Renderer("", "", "", LibraryBlob.LocalIP(ip), new Uri($"http://{ip}/"), "");
            var next = new VideoServer(video.Path, destination, selection: video);
            string offer;
            try { offer = LibraryBlob.StreamOffer(next.Url); }
            catch { next.Dispose(); throw; }
            stream?.Dispose();
            stream = next;
            streamId = id;
            return offer;
        }

        internal void CloseStream(string id)
        {
            if (streamId != id) return;
            stream?.Dispose();
            stream = null;
            streamId = null;
        }

        internal async Task<LibraryPlayback> CastAsync(MainWindow window, string id, string ip, Renderer? selected)
        {
            var video = Files.Video(id);
            var state = await window.CastSelectionAsync(video, ip, selected, Token);
            if (Token.IsCancellationRequested)
            {
                window.ReleaseSelection(video);
                Token.ThrowIfCancellationRequested();
            }
            casting = video;
            castId = id;
            return state;
        }

        internal async Task<LibraryPlayback> ControlAsync(MainWindow window, string id, string action, int seconds)
        {
            if (casting == null || castId != id) return LibraryPlayback.Ended;
            var video = casting;
            var state = await window.ControlSelectionAsync(video, action, seconds);
            Token.ThrowIfCancellationRequested();
            if (video != casting) return LibraryPlayback.Ended;
            if (!state.Active) casting = null;
            return state;
        }

        internal void Close(MainWindow window)
        {
            lifetime.Cancel();
            lifetime.Dispose();
            foreach (var blob in replies) blob.Dispose();
            replies.Clear();
            backdrop?.Dispose();
            stream?.Dispose();
            window.ReleaseSelection(casting);
        }
    }

    private void CheckReaders()
    {
        foreach (var entry in readers.ToArray())
        {
            if (peers.AllowsLibrary(entry.Key, entry.Value.Address!)) continue;
            readers.Remove(entry.Key);
            entry.Value.Close(window);
        }
    }

    private Session Reader(string sender, IPAddress ip)
    {
        if (!peers.AllowsLibrary(sender, ip)) throw Offline();
        if (readers.TryGetValue(sender, out var session))
        {
            if (ip.Equals(session.Address)) return session;
            readers.Remove(sender);
            session.Close(window);
        }
        var files = new VideoLibrary(Local.Files.Root);
        if (files.RootIdentity != Local.Files.RootIdentity) throw LibraryEntry.Changed();
        return readers[sender] = new Session(files, ip);
    }

    private async Task<string> ServeAsync(string sender, IPAddress ip, string request)
    {
        if (local == null) throw new IOException("这台电脑还没有共享视频。");
        if (!PeerPacket.ValidLibraryRequest(request)) throw new IOException("无效的共享视频请求。");
        var parts = request.Split(',');
        string action = parts[0], id = parts[1];
        try
        {
            var session = Reader(sender, ip);
            if (session.Pending >= 6) throw new PlaybackBusyException();
            session.Pending++;
            try
            {
                void CheckAccess()
                {
                    session.Token.ThrowIfCancellationRequested();
                    if (!peers.AllowsLibrary(sender, ip))
                    {
                        CheckReaders();
                        throw Offline();
                    }
                }

                switch (action)
                {
                    case "list":
                        int offset = int.Parse(parts[2], CultureInfo.InvariantCulture);
                        var page = await session.PageAsync(id == "-" ? "" : id, offset);
                        CheckAccess();
                        return session.Offer(DesktopLibraryWire.Page(page));
                    case "art":
                        var art = await PreviewLocalAsync(session, id);
                        CheckAccess();
                        return session.Offer(DesktopLibraryWire.Art(art));
                    case "backdrop":
                        var requestedPage = session.CurrentPage;
                        var jpeg = await BackdropLocalAsync(session, id);
                        CheckAccess();
                        if (jpeg == null || requestedPage != session.CurrentPage) throw new IOException();
                        // Send one bounded raw JPEG in the existing signed blob.
                        return session.OfferBackdrop(jpeg);
                    case "open": return session.Open(id);
                    case "close": session.CloseStream(id); return "ok";
                    default:
                        var state = action == "cast"
                            ? await session.CastAsync(window, id, parts[2], null)
                            : await session.ControlAsync(window, id, action,
                                action == "seek" ? int.Parse(parts[2], CultureInfo.InvariantCulture) : 0);
                        CheckAccess();
                        return state.Encode();
                }
            }
            finally { session.Pending--; }
        }
        catch (PlaybackBusyException) { throw new IOException("片源电脑正在处理其他操作，请稍后重试。"); }
        catch (Exception)
        {
            // Underlying exceptions can include the full local path or a private endpoint.
            throw new IOException(action == "cast" ? "未能投屏，请确认片源电脑也能找到这台电视。" :
                "无法访问此项目，请刷新共享目录后重试。");
        }
    }
}
