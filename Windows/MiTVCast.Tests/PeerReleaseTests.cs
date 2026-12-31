using System.IO;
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
    }
}
