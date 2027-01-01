using System.IO;
using System.Text;

namespace MiTVCast.Tests;

internal static class LocalDeviceNameTests
{
    internal static void Run(string folder, Action<bool, string> check)
    {
        string root = Path.Combine(folder, "label-" + Guid.NewGuid().ToString("N"));
        string directory = Path.Combine(root, "MiTVCast");
        string path = Path.Combine(directory, "device-name.txt");
        const string fallback = "PC-01";
        string Read() => LocalDeviceName.Load(root, fallback);
        try
        {
            check(Read() == fallback && !Directory.Exists(root), "An absent device name uses the system name without writing files");
            Directory.CreateDirectory(directory);
            const string example = "Mira's Studio";
            File.WriteAllText(path, example, new UTF8Encoding(false));
            check(Read() == example, "UTF-8 device name keeps the ASCII apostrophe and spaces");
            File.WriteAllText(path, "  " + example + "  \r\n", new UTF8Encoding(true));
            check(Read() == example, "A UTF-8 BOM and final text editor newline are supported");
            string limit = new string('云', 32);
            File.WriteAllText(path, limit + "\r\n", new UTF8Encoding(true));
            check(Read() == limit, "The full 96-byte discovery limit is available with BOM and CRLF");
            foreach (var value in new[] { limit + "a", new string('x', 8192), " ", "", "a\nb", "a\tb", "a\0b",
                         "a\u202Eb", "a\u2028b", "a/b", @"a\b" })
            {
                File.WriteAllText(path, value);
                check(Read() == fallback, "Invalid device label falls back identically for peers and TV");
            }
            File.WriteAllBytes(path, new byte[] { 0xE0, 0x80, 0x80 });
            check(Read() == fallback, "Malformed UTF-8 cannot introduce replacement characters in announcements");
            File.WriteAllText(path, example);
            using (File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None))
                check(Read() == fallback, "Locked name settings cannot prevent device discovery");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
