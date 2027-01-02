using System.IO;
using System.Web.Script.Serialization;

namespace MiTVCast.Tests;

internal static class CinemaRelayTests
{
    internal static async Task RunAsync(string folder, Action<bool, string> check)
    {
        string dir = Directory.CreateDirectory(Path.Combine(folder, Guid.NewGuid().ToString("N"))).FullName;
        var origin = new OnlineSubscription("测试", new Uri("https://cinema.example/api.php/provide/vod/"));
        new OnlineSubscriptions(dir, false).Save(new[] { origin });
        string source = new VodSite(origin).Source;
        byte[] payload = Enumerable.Range(0, 49153).Select(i => (byte)i).ToArray();
        int launched = 0, running = 0, finished = 0;
        var six = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<byte[]> Read(string key, string query, CancellationToken token)
        {
            Interlocked.Increment(ref launched);
            if (key != source) throw new InvalidDataException();
            if (query == "large") return new byte[(2 << 20) + 1];
            if (query == "fail") throw new IOException("private diagnostic");
            if (query == "wait")
            {
                if (Interlocked.Increment(ref running) == 6) six.TrySetResult(true);
                try { await Task.Delay(15000, token); }
                finally
                {
                    Interlocked.Decrement(ref running);
                    if (token.IsCancellationRequested && Interlocked.Increment(ref finished) == 6)
                        cancelled.TrySetResult(true);
                }
            }
            return payload;
        }

        using var tv = new SocketTV();
        using var share = new VodShare(dir, () => { },
            (_, _) => Task.FromResult<IReadOnlyList<OnlineEntry>>(Array.Empty<OnlineEntry>()), Read);
        share.Update(new[] { tv.Target }, true, false);
        share.Start(tv.Target, new[] { origin });
        using var peer = await tv.AcceptAsync(new JavaScriptSerializer().Serialize(new
        {
            op = "hello", version = 1, receiverID = tv.ID, vodCatalog = 1, cinema = 1
        }));
        var offer = new TVMessage(await peer.ReadAsync());
        check(offer.Operation == "vodOffer" && offer.Number("cinema") == 1 && offer.Text("source") == source &&
            launched == 0, "new TVs receive a cinema capability only on a granted source");

        async Task<string> Ask(string query)
        {
            string requestId = Guid.NewGuid().ToString("D");
            await peer.SendAsync(new { op = "cinema", source, requestId, query });
            return requestId;
        }

        async Task Empty(string request)
        {
            var page = new TVMessage(await peer.ReadAsync());
            check(page.Operation == "cinemaPage" && page.Text("requestId") == request &&
                page.Number("offset") == 0 && page.Number("total") == 0 && page.Text("data") == "",
                "relay errors are empty and scoped to the original request");
        }

        await Empty(await Ask(new string('影', 683)));
        check(launched == 0, "query limit is measured in UTF-8 bytes");
        await Empty(await Ask("large"));
        await Empty(await Ask("fail"));
        string request = await Ask("metadata");
        string oldRequest = Guid.NewGuid().ToString("D");
        await peer.SendAsync(new { op = "vodBrowse", source, id = "", requestId = oldRequest });
        var text = new System.Text.StringBuilder();
        string expected = Convert.ToBase64String(payload);
        bool legacy = false;
        while (!legacy || text.Length < expected.Length)
        {
            var frame = new TVMessage(await peer.ReadAsync());
            if (frame.Operation == "vodPage" && frame.Text("requestId") == oldRequest)
            {
                legacy = true;
                continue;
            }
            var part = frame.Text("data")!;
            check(frame.Operation == "cinemaPage" && frame.Text("requestId") == request &&
                frame.Number("offset") == text.Length && frame.Number("total") == expected.Length &&
                part.Length is > 0 and <= 32768, "cinema frames are bounded and use base64 character offsets");
            text.Append(part);
        }
        check(legacy && text.ToString() == expected, "cinema and legacy replies can share one socket without corruption");

        int before = launched;
        for (int i = 0; i < 24; i++) await Ask("wait");
        await Empty(await Ask("wait"));
        if (await Task.WhenAny(six.Task, Task.Delay(3000)) != six.Task) throw new TimeoutException("No active relay requests");
        check(running == 6 && launched == before + 6, "relay caps simultaneous jobs and rejects excess queued work");
        peer.Dispose();
        if (await Task.WhenAny(cancelled.Task, Task.Delay(3000)) != cancelled.Task)
            throw new TimeoutException("Pending requests survived the TV disconnect");
        share.Stop();
        check(launched == before + 6 && running == 0, "disconnect cancels in-flight and queued relay work");
    }
}
