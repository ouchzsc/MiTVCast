using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

namespace MiTVCast;

// Shared by Setup and the desktop settings window. The host installer is deliberately
// outside Current, so an application-only update never installs or starts a service.
internal static class SunshinePackage
{
    public const string Version = "v2026.914.233613";
    public const string ServiceName = "SunshineService";
    public const string FileName = "Sunshine-Windows-AMD64-installer.msi";
    public const string Url = "https://github.com/SunshineStream/Sunshine/releases/download/" + Version + "/" + FileName;
    public const int Size = 33710080;
    private const string Digest = "1d7fed8beecd5889dc7ff14cf9f42d6d38f37c3066c13c6c2a5f4e91847e0ccf";

    private static string CachePath()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (local.Length == 0 || !Path.IsPathRooted(local) || local.StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException("请使用本机个人应用目录安装桌面组件。");
        string path = local;
        foreach (var part in new[] { "", "MiTVCast", "Desktop" })
        {
            path = Path.Combine(path, part);
            if ((Directory.CreateDirectory(path).Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("桌面组件目录不能使用链接或目录联接。");
        }
        var msi = Path.Combine(path, "Sunshine-" + Version + ".msi");
        if (File.Exists(msi) && (File.GetAttributes(msi) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("桌面组件不能使用链接。");
        return msi;
    }

    internal static void Verify(Stream stream)
    {
        using var sha = SHA256.Create();
        stream.Position = 0;
        if (stream.Length != Size ||
            !string.Equals(BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", ""), Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Sunshine 安装包未通过 SHA-256 校验，请重新获取安装包。");
        stream.Position = 0;
    }

    public static void Cache(Stream source)
    {
        Verify(source);
        string path = CachePath();
        string temp = path + "." + Guid.NewGuid().ToString("N");
        var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output) source.CopyTo(output);
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }
        finally { File.Delete(temp); }
    }

    // Keep the same verified bytes read-locked while Windows Installer is running.
    public static FileStream? OpenVerified()
    {
        string path = CachePath();
        if (!File.Exists(path)) return null;
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try { Verify(file); return file; }
        catch { file.Dispose(); throw; }
    }

    public static Process StartInstaller(FileStream package)
    {
        if (!string.Equals(package.Name, CachePath(), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Sunshine 安装包路径已变化。");
        return Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
            "/i \"" + package.Name + "\"") { UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory })
            ?? throw new IOException("无法启动 Windows 安装程序。");
    }
}
