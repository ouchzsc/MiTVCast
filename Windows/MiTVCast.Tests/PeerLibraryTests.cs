using System.IO;
using System.Net;
using System.Text;

namespace MiTVCast.Tests;

internal static class PeerLibraryTests
{
    private const string Id = "5D593BDF-AF31-41AC-94E3-3DF276ADB801";

    // This transport simulates a Mac, including a signed discovery challenge
    // and out-of-order thumbnail replies. No network sockets are involved.
    private sealed class Link : IPeerLink
    {
        internal readonly IPAddress Address = IPAddress.Parse("192.168.2.20");
        internal readonly IPAddress Wrong = IPAddress.Parse("192.168.2.21");
        internal readonly List<PeerPacket> Queries = new(), Replies = new();
        private readonly PeerIdentity mac;
        public event Action<byte[], IPAddress>? Received;
        public bool Ready { get; private set; }
        internal Link(PeerIdentity identity) => mac = identity;
        public void Stop() => Ready = false;
        public void Discover(byte[] find) { Ready = true; Send(Address, find); }
        public void Deliver(byte[] packet, IPAddress ip) => Received?.Invoke(packet, ip);
        public void Send(IPAddress address, byte[] packet)
        {
            if (!Ready || !Address.Equals(address)) return;
            var p = PeerPacket.Parse(packet, mac.Id, PeerPacket.Now) ?? throw new Exception("invalid packet");
            byte[] Answer(PeerPacket query, string value) => PeerPacket.Create(mac, query.From, query.Nonce,
                query.Op == "find" ? "here" : "ok", "Mac", value, PeerPacket.Now);
            switch (p.Op)
            {
                case "find": Deliver(Answer(p, "Mac,1"), Address); break;
                case "status": Deliver(Answer(p, "ready"), Address); break;
                case "lib1":
                    Queries.Add(p);
                    Deliver(Answer(p, "wrong address"), Wrong);
                    if (Queries.Count == 3)
                        foreach (var q in Queries.AsEnumerable().Reverse()) Deliver(Answer(q, q.Value), Address);
                    break;
                default: Replies.Add(p); break;
            }
        }
    }

    public static async Task RunAsync(string folder, Action<bool, string> check)
    {
        await CheckPageSelectionAsync(check);
        using var mac = PeerIdentity.Generate();
        CheckProtocol(mac, check);
        var root = Path.Combine(folder, Guid.NewGuid().ToString("N"));
        string file = Path.Combine(root, "peer.bin");
        var calls = new List<string>();
        var link = new Link(mac);
        Task<string> Handler(string sender, IPAddress address, string value)
        {
            check(sender == mac.Id && link.Address.Equals(address), "library command bound to active Mac");
            calls.Add(value);
            return Task.FromResult("ok");
        }
        PeerHost Start()
        {
            var host = new PeerHost(file, (_, _) => throw new Exception("unexpected command"), link)
                { LibraryHandler = Handler };
            host.Restore();
            return host;
        }
        try
        {
            byte[][] packets;
            using (var host = Start())
            {
                var peer = host.Devices.Single();
                var values = Enumerable.Range(0, 3).Select(_ => "art," + Guid.NewGuid().ToString("D")).ToArray();
                var jobs = values.Select(v => host.LibraryRequestAsync(peer, v)).ToArray();
                var status = host.RequestAsync(peer, "status");
                check((await Task.WhenAll(jobs)).SequenceEqual(values) && await status == "ready" &&
                    link.Queries.Count == 3, "out-of-order previews do not overwrite each other or block status");
                await CheckPreviewCancellationAsync(host, peer, link, check);
                string to = link.Queries.First().From;
                packets = new[] { "list,-,0", "cast," + Id + ",192.168.2.30" }.Select(value =>
                    PeerPacket.Create(mac, to, PeerPacket.RandomHex(), "lib1", "Mac", value, PeerPacket.Now)).ToArray();
                foreach (var packet in packets)
                {
                    link.Deliver(packet, link.Wrong);
                    link.Deliver(packet, link.Address);
                    link.Deliver(packet, link.Address);
                }
                check(calls.Count == 2 && link.Replies.Count == 4 && link.Replies.All(p => p.Op == "ok"),
                    "only the correct sender address is served and retries return cached results");
            }
            using var next = Start();
            foreach (var packet in packets) link.Deliver(packet, link.Address);
            check(calls.Count == 3 && calls.Last() == "list,-,0",
                "after restart the page can be served again but a cast is never repeated");
            next.Grant(next.Devices.Single(), PeerAccess.None);
            link.Deliver(packets[0], link.Address);
            check(link.Replies.Last().Op == "err" && !next.AllowsLibrary(mac.Id, link.Address),
                "revoking permission blocks cached library responses");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static async Task CheckPreviewCancellationAsync(PeerHost host, PeerDevice peer, Link link, Action<bool, string> check)
    {
        // The simulated peer answers only the initial three previews. All subsequent
        // queries wait for a retry until the corresponding page is cancelled.
        using var previous = new CancellationTokenSource();
        int sent = link.Queries.Count;
        var hd = host.LibraryRequestAsync(peer, "backdrop," + Id, previous.Token);
        check(!hd.IsCompleted && link.Queries.Count == sent + 1, "HD request is waiting for a signed reply");
        previous.Cancel();
        try { await hd; throw new Exception("cancelled HD request completed"); }
        catch (OperationCanceledException) { }
        var skipped = host.LibraryRequestAsync(peer, "art," + Id, previous.Token);
        try { await skipped; throw new Exception("obsolete preview was sent"); }
        catch (OperationCanceledException) { }
        check(hd.IsCanceled && skipped.IsCanceled && link.Queries.Count == sent + 1,
            "leaving a page stops retries and prevents queued previews from sending");

        // The new page must still be able to use every slot in the existing request limit.
        using var next = new CancellationTokenSource();
        var jobs = Enumerable.Range(0, 32).Select(_ => host.LibraryRequestAsync(peer, "art," + Id, next.Token)).ToArray();
        try
        {
            check(jobs.All(job => !job.IsCompleted), "cancelled HD request releases its pending slot");
            var overflow = host.LibraryRequestAsync(peer, "art," + Id, next.Token);
            check(overflow.IsFaulted && overflow.Exception?.InnerException is IOException,
                "pending library requests are still bounded at 32");
        }
        finally { next.Cancel(); }
        try { await Task.WhenAll(jobs); throw new Exception("cancelled previews completed"); }
        catch (OperationCanceledException) { }
        check(jobs.All(job => job.IsCanceled) && await host.RequestAsync(peer, "status") == "ready",
            "cancelling page previews leaves unrelated peer commands available");
    }

    private static async Task CheckPageSelectionAsync(Action<bool, string> check)
    {
        static LibraryPage Page(string id) => new("", 0, 1,
            new[] { new LibraryItem(id, "clip.mp4", false, 1) }, supportsBackdrop: true);
        var previous = Page(Id);
        var latest = Page("5D593BDF-AF31-41AC-94E3-3DF276ADB802");
        var pages = new DesktopLibrary.PageSelection();
        await pages.TrackAsync(Task.FromResult(previous), default);
        check(pages.Current?.OffersBackdrop(Id) == true, "completed list grants its visible backdrop");

        // Control completion order without relying on filesystem speed or timer delays.
        var first = new TaskCompletionSource<LibraryPage>();
        var second = new TaskCompletionSource<LibraryPage>();
        var a = pages.TrackAsync(first.Task, default);
        var b = pages.TrackAsync(second.Task, default);
        check(pages.Current == null, "starting a new list revokes the previous page immediately");
        first.SetResult(previous);
        check(await a == previous && pages.Current == null, "obsolete list cannot grant HD while a newer list is pending");
        second.SetResult(latest);
        check(await b == latest && pages.Current == latest, "latest list grants its own page");

        first = new TaskCompletionSource<LibraryPage>();
        a = pages.TrackAsync(first.Task, default);
        await pages.TrackAsync(Task.FromResult(latest), default);
        first.SetResult(previous);
        check(await a == previous && pages.Current == latest && !latest.OffersBackdrop(Id),
            "a late list still answers its caller without overwriting the current HD grant");

        first = new TaskCompletionSource<LibraryPage>();
        a = pages.TrackAsync(first.Task, default);
        try
        {
            await pages.TrackAsync(Task.FromException<LibraryPage>(new IOException()), default);
            throw new Exception("failed list unexpectedly succeeded");
        }
        catch (IOException) { }
        first.SetResult(previous);
        await a;
        check(pages.Current == null, "failed navigation cannot resurrect a stale backdrop grant");

        await pages.TrackAsync(Task.FromResult(previous), default);
        using var cancel = new CancellationTokenSource();
        second = new TaskCompletionSource<LibraryPage>();
        b = pages.TrackAsync(second.Task, cancel.Token);
        cancel.Cancel();
        second.SetResult(latest);
        try { await b; throw new Exception("cancelled list unexpectedly succeeded"); }
        catch (OperationCanceledException) { }
        check(pages.Current == null, "cancellation before publication leaves neither page authorized");
    }

    internal static void CheckProtocol(PeerIdentity sender, Action<bool, string> check)
    {
        // Generated independently with CryptoKit and a disposable test identity.
        const string sample = "MC2|0188bad42be2eb52e5fe317c6426a645|22222222222222222222222222222222|1800000000|" +
            "33333333333333333333333333333333|lib1|TWFj|Y2FzdCw1RDU5M0JERi1BRjMxLTQxQUMtOTRFMy0zREYyNzZBREI4MDEsMTkyLjE2OC4xLjc=|" +
            "BLbhgAjDh7Qo/e6QNJ3iOIznTZvVJeoSdvPM5nKSU6ClI1RR8NNHgTQl9d+jAxaPhR0JVSGKgWq3CsgYP2auEe8=." +
            "B9aa3rERupKQpyWO8tLrJAxR1yjvHiSr9UmYt/BHMgAUx3yWcDeIGasf94IyCPuZvY81raW+Lz4dsky+K7qivg==";
        string target = new('2', 32);
        const long now = 1800000000;
        check(PeerPacket.Parse(Encoding.ASCII.GetBytes(sample), target, now)?.Value == $"cast,{Id},192.168.1.7",
            "macOS lib1 cast signature and UUID case");
        PeerPacket? Decode(string value) => PeerPacket.Parse(
            PeerPacket.Create(sender, target, PeerPacket.RandomHex(), "lib1", "PC", value, now), target, now);
        string[] reads = { "list,-,0", $"list,{Id},10000000", $"art,{Id.ToLowerInvariant()}", $"backdrop,{Id}", $"open,{Id}",
            $"close,{Id}", $"state,{Id}" };
        string[] writes = { $"cast,{Id},10.0.0.1", $"cast,{Id},172.31.255.1", $"cast,{Id},192.168.1.10",
            $"seek,{Id},8640000", $"pause,{Id}", $"resume,{Id}", $"stop,{Id}" };
        foreach (string value in reads.Concat(writes))
        {
            var p = Decode(value);
            check(p?.Value == value && p.TransientLibraryRequest == reads.Contains(value), "lib1 " + value.Split(',')[0]);
        }
        string[] invalid = { "list,,0", "list,-,-32", "list,-,000", "list,-,33", "list,-,10000032", "list,-,0,",
            "open,../film.mp4", "open,http://example.org", "art,-", $"art,{{{Id}}}", $"stop,{Id},1", $"pause, {Id}",
            "open," + Guid.Empty.ToString("D"), "backdrop,-", $"backdrop,{Id},1", "backdrop,../poster.jpg",
            $"seek,{Id},+1", $"seek,{Id},8640001", $"seek,{Id},１", $"play,{Id}", $"cast,{Id},10.1",
            $"cast,{Id},10.0.01.1", $"cast,{Id},172.32.1.2", $"cast,{Id},127.0.0.1", $"cast,{Id},192.168.1.1:80",
            $"cast,{Id},192.168.1.1/" };
        check(invalid.All(value => Decode(value) == null), "reject invalid media paths, IDs, destinations and limits");
    }
}
