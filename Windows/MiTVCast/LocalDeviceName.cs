using System.IO;
using System.Text;

namespace MiTVCast;

// One display label for this run. It never participates in identity or permission checks.
internal static class LocalDeviceName
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const int Limit = 96;
    internal static string Current { get; } = Load(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.MachineName);

    internal static string Load(string localData, string fallback)
    {
        if (string.IsNullOrEmpty(localData)) return fallback;
        try
        {
            string directory = Path.Combine(localData, "MiTVCast");
            string path = Path.Combine(directory, "device-name.txt");
            if (!File.Exists(path) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return fallback;

            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            // Allow a UTF-8 BOM and one trailing line ending from a text editor.
            if (input.Length is 0 or > Limit + 5) return fallback;
            using var reader = new BinaryReader(input);
            string value = Utf8.GetString(reader.ReadBytes((int)input.Length));
            if (value.StartsWith("\uFEFF", StringComparison.Ordinal)) value = value.Substring(1);
            if (value.EndsWith("\r\n", StringComparison.Ordinal)) value = value.Substring(0, value.Length - 2);
            else if (value.EndsWith("\n", StringComparison.Ordinal)) value = value.Substring(0, value.Length - 1);

            if (!PeerPacket.SafeText(value)) return fallback;
            value = value.Trim();
            return value.Length > 0 && Utf8.GetByteCount(value) <= Limit &&
                TVMessage.Clean(value, "", Limit) == value ? value : fallback;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                      or NotSupportedException or System.Security.SecurityException)
        {
            return fallback;
        }
    }
}
