using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace MiTVCast.Tests;

internal static class PeerReleaseTests
{
    private const string Hash = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";

    private static string Metadata(string suffix = "-FFmpeg", bool duplicate = false)
    {
        string file = "MiTVCast-Windows-1.10" + suffix + ".zip";
        string asset = "{\"name\":\"" + file + "\",\"digest\":\"sha256:" + Hash + "\",\"size\":3," +
            "\"browser_download_url\":\"https://github.com/ouchzsc/MiTVCast/releases/download/v1.10.0/" + file + "\"}";
        return "{\"tag_name\":\"v1.10.0\",\"draft\":false,\"prerelease\":false,\"assets\":[" +
            asset + (duplicate ? "," + asset : "") + "]}";
    }

    private static void Reject(Action check)
    {
        try { check(); }
        catch (IOException) { return; }
        throw new Exception("Accepted invalid MiTVCast update.");
    }

    internal static void Run()
    {
        var previous = new Version(1, 9, 0, 0);
        var data = Metadata();
        var full = PeerRelease.Select(data, previous, true) ?? throw new Exception("Missing release.");
        if (full.Number != "1.10" || PeerRelease.Select(data, new Version(1, 10, 0, 0), true) != null ||
            PeerRelease.Select(data, new Version(1, 10, 1, 0), true) != null ||
            PeerRelease.Select(Metadata(""), previous, false)?.Number != "1.10" ||
            PeerRelease.Select(data, previous, false)?.Number != "1.10") throw new Exception("Wrong upgrade version.");
        foreach (var invalid in new[] {
            data.Replace("v1.10.0", "v1.10-beta"), data.Replace("v1.10.0", "v1.9.1"),
            data.Replace("github.com", "github.com.example.org"), data.Replace(Hash, new string('z', 64)),
            data.Replace("false", "true"), data.Replace(":3,", ":135000000,"), Metadata(duplicate: true), Metadata("")
        }) Reject(() => PeerRelease.Select(invalid, previous, true));
        full.Verify(Encoding.ASCII.GetBytes("abc"));
        Reject(() => full.Verify(Encoding.ASCII.GetBytes("abd")));
        Reject(() => full.Verify(Encoding.ASCII.GetBytes("ab")));
        Console.WriteLine("OK  Release source, version, edition, size and digest");
        Offline();
        Transfer();
    }

    private static void Offline()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var q = signer.ExportParameters(false).Q;
        string key = Convert.ToBase64String(new byte[] { 4 }.Concat(q.X!).Concat(q.Y!).ToArray());
        const string manifest = "MiTVCast-Windows-FFmpeg-v1|1.9.2|3|" + Hash;
        string signature = Convert.ToBase64String(signer.SignData(Encoding.ASCII.GetBytes(manifest), HashAlgorithmName.SHA256));
        const string identifier = "5D593BDF-AF31-41AC-94E3-3DF276ADB801";
        string wire = $"65535,{identifier},1.9.2,3,{Hash},{signature}";
        var offer = LanRelease.Parse(wire) ?? throw new Exception("Missing offline offer.");
        if (!offer.VerifyWith(key) || offer.IsTrusted || !offer.IsNewerThan(new Version(1, 9, 1, 0)) ||
            offer.IsNewerThan(new Version(1, 9, 2, 0)) || offer.IsNewerThan(new Version(1, 10, 0, 0)))
            throw new Exception("Invalid release signature or version ordering.");
        Reject(() => PeerRelease.Offline(offer, new Version(1, 9, 1)));
        Reject(() => new PeerLanUpdate(IPAddress.Parse("192.168.1.10"), offer));
        foreach (string altered in new[] { wire.Replace("1.9.2", "1.9.3"), wire.Replace(",3,", ",4,"),
            wire.Replace(Hash, new string('b', 64)), wire.Replace(signature, Convert.ToBase64String(new byte[64])) })
            if (LanRelease.Parse(altered)?.VerifyWith(key) != false) throw new Exception("Accepted an altered manifest.");
        foreach (string version in new[] { "", "1.9", "1.9.2.0", "1.09.2", "1.-2.3", "1.2.65536", "1.9.2-beta", "v1.9.2" })
            if (LanRelease.Parse(wire.Replace("1.9.2", version)) != null) throw new Exception("Noncanonical version.");
        foreach (string length in new[] { "", "0", "03", "+3", " 3", "134217729", "2147483648" })
            if (LanRelease.Parse(wire.Replace(",3,", "," + length + ",")) != null) throw new Exception("Invalid length.");
        foreach (string invalid in new[] { wire.Replace(Hash, Hash.ToUpperInvariant()), wire.Replace(Hash, Hash.Substring(1)),
            wire.Replace(signature, ""), wire.Replace(signature, Convert.ToBase64String(new byte[65])),
            wire.Replace(signature, new string('*', 88)), wire + ",file" })
            if (LanRelease.Parse(invalid) != null) throw new Exception("Invalid release hash or signature.");
        if (PeerLanUpdate.SourceUrl(IPAddress.Parse("192.168.1.10"), offer) != $"http://192.168.1.10:65535/{identifier}/video.zip")
            throw new Exception("Transfer URL did not match the bound endpoint.");
        foreach (var ip in new[] { "127.0.0.1", "0.0.0.0", "169.254.1.1", "172.32.0.1", "203.0.113.8", "::1", "::ffff:192.168.1.2" })
            Reject(() => PeerLanUpdate.SourceUrl(IPAddress.Parse(ip), offer));
        Console.WriteLine("OK  Offline signatures, pinned-key enforcement, canonical manifest, version ordering and source URL");
    }

    private static void Transfer()
    {
        int percent = 0;
        byte[] Read(HttpStatusCode status, string text, int length, bool encoded = false, CancellationToken token = default)
        {
            using var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(Encoding.ASCII.GetBytes(text)) };
            response.Content.Headers.ContentLength = length;
            if (encoded) response.Content.Headers.ContentEncoding.Add("gzip");
            return PeerUpdater.ReadBodyAsync(response, 3, token, n => percent = n).GetAwaiter().GetResult();
        }
        if (Encoding.ASCII.GetString(Read(HttpStatusCode.OK, "abc", 3)) != "abc" || percent != 100)
            throw new Exception("LAN body length or progress.");
        Reject(() => Read(HttpStatusCode.Redirect, "abc", 3));
        Reject(() => Read(HttpStatusCode.PartialContent, "abc", 3));
        Reject(() => Read(HttpStatusCode.OK, "abc", 2));
        Reject(() => Read(HttpStatusCode.OK, "abc", 4));
        Reject(() => Read(HttpStatusCode.OK, "ab", 3));
        Reject(() => Read(HttpStatusCode.OK, "abcd", 3));
        Reject(() => Read(HttpStatusCode.OK, "abc", 3, true));
        try
        {
            Read(HttpStatusCode.OK, "abc", 3, token: new CancellationToken(true));
            throw new Exception("Accepted a cancelled LAN transfer.");
        }
        catch (OperationCanceledException) { }
        Console.WriteLine("OK  Exact LAN body size, cancellation, progress, redirect and encoding refusal");
    }
}
