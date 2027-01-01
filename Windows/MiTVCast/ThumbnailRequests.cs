namespace MiTVCast;

// Each socket has its own current page. Never grant access to every ID ever issued by VideoLibrary.
internal sealed class ThumbnailRequests : IDisposable
{
    private static readonly SemaphoreSlim decoder = new(1, 1);
    private static readonly SemaphoreSlim backdropDecoder = new(1, 1);
    private readonly ReceiverSocket socket;
    private readonly VideoLibrary folder;
    private readonly CancellationToken session;
    private readonly HashSet<string> visible = new(StringComparer.Ordinal);
    private CancellationTokenSource? batch, selection;
    private int pending;

    public ThumbnailRequests(ReceiverSocket socket, VideoLibrary folder, CancellationToken session)
    {
        this.socket = socket;
        this.folder = folder;
        this.session = session;
    }

    public void SetPage(LibraryPage page)
    {
        visible.Clear();
        foreach (var item in page.Items)
            if (!item.Folder || socket.SupportsEpisodes && item.Episodes is >= 0 && folder.IsCollection(item.Id))
                visible.Add(item.Id);
    }

    public Task RequestAsync(string id, string requestId, bool backdrop)
    {
        if (!visible.Contains(id))
            return ReplyAsync(id, requestId, null, backdrop, default);
        CancellationToken token;
        if (backdrop)
        {
            // The screen has one background. A new selection supersedes an old decode
            // without cancelling the queue of small grid images.
            CancelSelection();
            selection = CancellationTokenSource.CreateLinkedTokenSource(session);
            token = selection.Token;
        }
        else
        {
            if (Volatile.Read(ref pending) >= VideoLibrary.PageSize)
                return ReplyAsync(id, requestId, null, false, default);
            batch ??= CancellationTokenSource.CreateLinkedTokenSource(session);
            token = batch.Token;
            Interlocked.Increment(ref pending);
        }
        _ = ProduceAsync(id, requestId, backdrop, token);
        return Task.CompletedTask;
    }

    private async Task ProduceAsync(string id, string requestId, bool backdrop, CancellationToken token)
    {
        var gate = backdrop ? backdropDecoder : decoder;
        var profile = backdrop ? ThumbnailProfile.Backdrop :
            socket.SupportsEpisodes ? ThumbnailProfile.TV : ThumbnailProfile.Legacy;
        try
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
            byte[]? jpeg = null;
            try
            {
                jpeg = await Task.Run(() => folder.Thumbnail(id, token, profile), token).ConfigureAwait(false);
            }
            catch (Exception) { /* An unavailable or invalid image is just a missing preview. */ }
            finally { gate.Release(); }
            if (!token.IsCancellationRequested)
                await ReplyAsync(id, requestId, jpeg, backdrop, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (System.IO.IOException) { /* The directory loop handles a lost connection. */ }
        finally { if (!backdrop) Interlocked.Decrement(ref pending); }
    }

    private async Task ReplyAsync(string id, string requestId, byte[]? jpeg, bool backdrop, CancellationToken token)
    {
        if (!backdrop)
        {
            await socket.SendAsync(new { op = "thumbnail", id, requestId, data = jpeg == null ? "" : Convert.ToBase64String(jpeg) },
                session, token).ConfigureAwait(false);
            return;
        }

        // Offsets and total are byte counts, not Base64 character counts. An empty
        // response still sends one frame so a missing picture cannot stall the TV.
        int total = jpeg?.Length ?? 0;
        const int chunk = ThumbnailImage.MaxJpegBytes;
        for (int offset = 0; ; offset += chunk)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(chunk, total - offset);
            string data = count == 0 ? "" : Convert.ToBase64String(jpeg!, offset, count);
            await socket.SendAsync(new { op = "backdrop", id, requestId, offset, total, data },
                session, token).ConfigureAwait(false);
            if (offset + count >= total) return;
        }
    }

    private void CancelSelection()
    {
        selection?.Cancel();
        selection?.Dispose();
        selection = null;
    }

    public void Cancel(bool clearPage = false)
    {
        if (clearPage) visible.Clear();
        CancelSelection();
        batch?.Cancel();
        batch?.Dispose();
        batch = null;
    }

    public void Dispose() => Cancel();
}
