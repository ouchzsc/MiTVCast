using System.IO;
using System.Text;

namespace MiTVCast;

// A TV can ask for several independent categories at once. Keep reading while
// those requests are pending, so disconnects cancel both queued and active work.
internal static class CinemaRelay
{
    private const int Parallelism = 6;
    private const int QueueLimit = 24;
    private const int MaxBytes = 2 << 20;
    private const int Chunk = 32768;

    internal static async Task ServeAsync(ReceiverSocket socket, VodCatalog legacy,
        Func<string, string, CancellationToken, Task<byte[]>>? read, CancellationTokenSource connection)
    {
        var token = connection.Token;
        using var slots = new SemaphoreSlim(Parallelism);
        var pending = new List<(string id, Task work)>();
        Task previousBrowse = Task.CompletedTask;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var message = await socket.ReadAsync(token).ConfigureAwait(false);
                if (message.Operation is "state" or "heartbeat") continue;
                if (message.Text("requestId") is not string request || !TVMessage.IsID(request) ||
                    message.Text("source") is not string source) throw new IOException();
                pending.RemoveAll(job => job.work.IsCompleted);
                if (pending.Any(job => job.id == request)) throw new IOException();
                if (message.Operation == "cinema" && read != null)
                {
                    if (source.Length != 64 || !source.All(Uri.IsHexDigit) ||
                        message.Text("query") is not string query || Encoding.UTF8.GetByteCount(query) > 2048 ||
                        pending.Count >= QueueLimit)
                    {
                        await ReplyAsync(socket, request, Array.Empty<byte>(), token).ConfigureAwait(false);
                        continue;
                    }
                    pending.Add((request, Run(Task.CompletedTask, async () =>
                    {
                        byte[] bytes;
                        try { bytes = await read(source, query, token).ConfigureAwait(false); }
                        catch (Exception) when (!token.IsCancellationRequested) { bytes = Array.Empty<byte>(); }
                        await ReplyAsync(socket, request, bytes, token).ConfigureAwait(false);
                    })));
                }
                else if (message.Operation == "vodBrowse" && message.Text("id") is string id && pending.Count < QueueLimit)
                {
                    // Legacy detail keys refer to the previous listing; preserve arrival order.
                    previousBrowse = Run(previousBrowse, async () =>
                    {
                        var chunks = await legacy.PageAsync(source, id, request, token).ConfigureAwait(false);
                        foreach (var chunk in chunks)
                            await socket.SendEncodedAsync(chunk, token).ConfigureAwait(false);
                    });
                    pending.Add((request, previousBrowse));
                }
                else throw new IOException();
            }
        }
        finally
        {
            connection.Cancel();
            await Task.WhenAll(pending.Select(job => job.work)).ConfigureAwait(false);
        }

        async Task Run(Task previous, Func<Task> perform)
        {
            try
            {
                await previous.ConfigureAwait(false);
                await slots.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    token.ThrowIfCancellationRequested();
                    await perform().ConfigureAwait(false);
                }
                finally { slots.Release(); }
            }
            catch (Exception)
            {
                // Failed socket writes must also unblock the one outstanding read.
                connection.Cancel();
            }
        }
    }

    // Offsets are base64 characters. Split on multiples of three bytes so only
    // the final frame can contain padding. ReceiverSocket serializes all writes.
    private static async Task ReplyAsync(ReceiverSocket socket, string requestId, byte[] bytes, CancellationToken token)
    {
        const int block = Chunk / 4 * 3;
        int size = bytes.Length <= MaxBytes ? bytes.Length : 0;
        int total = (size + 2) / 3 * 4;
        for (int index = 0; index < Math.Max(1, size); index += block)
        {
            token.ThrowIfCancellationRequested();
            string data = Convert.ToBase64String(bytes, index, Math.Min(size - index, block));
            int offset = index / 3 * 4;
            await socket.SendAsync(new { op = "cinemaPage", requestId, offset, total, data }, token).ConfigureAwait(false);
        }
    }
}
