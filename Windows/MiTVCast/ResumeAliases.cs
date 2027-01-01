using System.IO;

namespace MiTVCast;

// A local library organizer can record new-id old-id pairs during a move. Both
// are opaque MediaId values bound to the pinned file's volume, file ID, creation
// time, full path, size and last write. Never use this table to resolve a file.
internal static class ResumeAliases
{
    // A move may finish while the app is running. Re-read on the next cast.
    internal static string Resolve(string id) =>
        Load(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))
            .TryGetValue(id, out var old) ? old : id;

    internal static IReadOnlyDictionary<string, string> Load(string localData)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(localData)) return result;
        try
        {
            string folder = Path.Combine(localData, "MiTVCast");
            string path = Path.Combine(folder, "resume-aliases.txt");
            if (!File.Exists(path) || (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return result;
            using var file = File.OpenRead(path);
            if (file.Length is 0 or > 1024 * 1024) return result;
            using var reader = new StreamReader(file);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (reader.ReadLine() is { } line)
            {
                if (line.Length == 0) continue;
                if (line.Length != 129 || line[64] != ' ') return new Dictionary<string, string>();
                string current = line.Substring(0, 64), old = line.Substring(65);
                if (!Valid(current) || !Valid(old) || !seen.Add(current) || !seen.Add(old))
                    return new Dictionary<string, string>();
                result.Add(current, old);
            }
        }
        catch (Exception ex) when (VideoLibrary.IsFileError(ex)) { result.Clear(); }
        return result;
    }

    private static bool Valid(string id) => id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
