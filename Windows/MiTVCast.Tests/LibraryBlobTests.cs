using System.IO;
using System.Net;
using System.Net.Sockets;

namespace MiTVCast.Tests;

internal static class LibraryBlobTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var loopback = IPAddress.Loopback;
        check(loopback.Equals(LibraryBlob.LocalIP(loopback)), "Resolve only the selected peer's route");
        await CancelStalledOfferAsync(check);
        async Task Reject(string offer, string reason)
        {
            try { await LibraryBlob.FetchAsync(offer, loopback); }
            catch (IOException) { check(true, reason); return; }
            throw new Exception(reason);
        }

        var data = Enumerable.Repeat((byte)0xa3, 512 * 1024).ToArray();
        using var blob = new LibraryBlob(data, loopback, loopback);
        var fields = blob.Offer.Split(',');
        fields[2] = new string('0', 32);
        await Reject(string.Join(",", fields), "An incorrect token cannot consume the offer");
        check(data.SequenceEqual(await LibraryBlob.FetchAsync(blob.Offer, loopback)), "Round trip a maximum-size thumbnail offer");
        await Reject(blob.Offer, "Offer expires after one successful transfer");
        using var second = new LibraryBlob(data, loopback, loopback);
        var changed = second.Offer.Substring(0, second.Offer.Length - 1) + (second.Offer.EndsWith("0") ? "1" : "0");
        await Reject(changed, "Reject a response that does not match the signed digest");
        using var revoked = new LibraryBlob(data, loopback, loopback);
        revoked.Dispose();
        await Reject(revoked.Offer, "Revoking the offer closes its listener");

        const string uuid = "B21FBAF7-B8A3-483A-92E5-EAACD632B963";
        foreach (string id in new[] { uuid, uuid.ToLowerInvariant() })
        {
            var url = new Uri($"http://127.0.0.1:52190/{id}/video.m4v");
            var offer = LibraryBlob.StreamOffer(url);
            check(offer == $"stream,52190,{id},m4v" && LibraryBlob.StreamUrl(offer, loopback) == url &&
                  LibraryBlob.StreamUrl(offer, IPAddress.Parse("192.168.0.2")).Host == "192.168.0.2",
                  "Bind stream to discovered IP and preserve the server's token case");
        }
        foreach (string bad in new[]
        {
            $"stream,80,{uuid},mp4", $"stream,052190,{uuid},mp4", $"stream,52190,{uuid},zip",
            "stream,52190,../file,mp4", $"stream,52190,{uuid},mp4?x=2", $"stream,52190,{uuid},mp4,other"
        })
        {
            try { LibraryBlob.StreamUrl(bad, loopback); }
            catch (IOException) { check(true, "Reject malformed video descriptor"); continue; }
            throw new Exception("Invalid descriptor accepted");
        }
    }

    private static async Task CancelStalledOfferAsync(Action<bool, string> check)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var page = new CancellationTokenSource();
            using var guard = new CancellationTokenSource(5000);
            using var unblockAccept = guard.Token.Register(listener.Stop);
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            string offer = $"blob,{port},{new string('a', 32)},{new string('b', 64)}";
            var fetch = LibraryBlob.FetchAsync(offer, IPAddress.Loopback, page.Token);
            using var peer = await listener.AcceptTcpClientAsync();
            using var unblockRead = guard.Token.Register(peer.Close);
            using var stream = peer.GetStream();
            // Wait for the entire request instead of sleeping. Withhold the response
            // so only navigation can release the client's pending header read.
            var request = new byte[32];
            for (int at = 0; at < request.Length;)
            {
                int count = await stream.ReadAsync(request, at, request.Length - at);
                if (count == 0) throw new EndOfStreamException();
                at += count;
            }
            check(!fetch.IsCompleted && request.All(b => b == (byte)'a'), "preview is waiting for the TCP offer payload");
            page.Cancel();
            try { await fetch; throw new Exception("cancelled TCP offer unexpectedly completed"); }
            catch (OperationCanceledException) { }
            bool closed;
            try { closed = await stream.ReadAsync(request, 0, 1) == 0; }
            catch (IOException) { closed = true; } // A reset also releases the remote endpoint.
            check(closed && fetch.IsCanceled && !guard.IsCancellationRequested,
                "page cancellation closes the stalled TCP transfer before its normal timeout");
        }
        finally { listener.Stop(); }
    }
}
