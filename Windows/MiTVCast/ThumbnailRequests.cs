namespace MiTVCast;

// Each socket has its own current page. Never grant access to every ID ever issued by VideoLibrary.
internal sealed class ThumbnailRequests : IDisposable
{
    private static readonly SemaphoreSlim decoder = new(1, 1);
    private readonly ReceiverSocket socket;
    private readonly VideoLibrary folder;
    private readonly CancellationToken session;
    private readonly HashSet<string> visible = new(StringComparer.Ordinal);
    private CancellationTokenSource? batch;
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

    public Task RequestAsync(string id, string requestId)
    {
        if (!visible.Contains(id) || Volatile.Read(ref pending) >= VideoLibrary.PageSize)
            return ReplyAsync(id, requestId, null, default);
        batch ??= CancellationTokenSource.CreateLinkedTokenSource(session);
        Interlocked.Increment(ref pending);
        _ = ProduceAsync(id, requestId, batch.Token);
        return Task.CompletedTask;
    }

    private async Task ProduceAsync(string id, string requestId, CancellationToken token)
    {
        try
        {
            await decoder.WaitAsync(token).ConfigureAwait(false);
            byte[]? jpeg = null;
            try
            {
                jpeg = await Task.Run(() => folder.Thumbnail(id, token,
                    socket.SupportsEpisodes ? ThumbnailProfile.TV : ThumbnailProfile.Legacy), token).ConfigureAwait(false);
            }
            catch (Exception) { /* An unavailable or invalid image is just a missing preview. */ }
            finally { decoder.Release(); }
            if (!token.IsCancellationRequested)
                await ReplyAsync(id, requestId, jpeg, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (System.IO.IOException) { /* The directory loop handles a lost connection. */ }
        finally { Interlocked.Decrement(ref pending); }
    }

    private Task ReplyAsync(string id, string requestId, byte[]? jpeg, CancellationToken token) =>
        socket.SendAsync(new { op = "thumbnail", id, requestId, data = jpeg == null ? "" : Convert.ToBase64String(jpeg) },
            session, token);

    public void Cancel(bool clearPage = false)
    {
        if (clearPage) visible.Clear();
        batch?.Cancel();
        batch?.Dispose();
        batch = null;
    }

    public void Dispose() => Cancel();
}
