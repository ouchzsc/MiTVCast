using System.IO;

namespace MiTVCast.Tests;

internal static class SunshinePackageTests
{
    public static void Run(Action<bool, string> check)
    {
        var uri = new Uri(SunshinePackage.Url);
        check(uri.Scheme == "https" && uri.Host == "github.com" &&
            uri.AbsolutePath == "/SunshineStream/Sunshine/releases/download/" + SunshinePackage.Version + "/" +
                SunshinePackage.FileName && SunshinePackage.Version.StartsWith("v", StringComparison.Ordinal),
            "Sunshine installer uses a pinned official release");
        foreach (int size in new[] { 0, SunshinePackage.Size })
        {
            using var payload = new MemoryStream(new byte[size]);
            try { SunshinePackage.Verify(payload); throw new Exception("Unverified Sunshine package accepted"); }
            catch (InvalidDataException) { check(true, "reject tampered Sunshine installer of size " + size); }
        }
    }
}
