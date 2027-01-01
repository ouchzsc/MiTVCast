using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Principal;
using System.Windows.Forms;

namespace MiTVCast.Setup;

internal static class Program
{
    private const string Exe = "MiTVCast.exe";
    private static readonly string[] Files =
    {
        Exe, "MiTVCast.exe.config", "ffmpeg.exe", "sample.mp4",
        "FFmpeg-license.txt", "imageio-ffmpeg-LICENSE.txt", "README.txt"
    };

    [STAThread]
    private static void Main()
    {
        Application.EnableVisualStyles();
        var assembly = Assembly.GetExecutingAssembly();
        var version = assembly.GetName().Version!;
        string title = "MiTVCast " + version.ToString(3) + " · Windows 完整版";
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new IOException("请使用普通用户权限打开安装程序。");
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local) || !Path.IsPathRooted(local) || local.StartsWith(@"\\", StringComparison.Ordinal))
                throw new IOException("找不到本机个人应用目录。");
            string programs = Path.Combine(local, "Programs");
            string root = Path.Combine(programs, "MiTVCast");
            string current = Path.Combine(root, "Current");
            CheckFolder(local);
            if (Directory.Exists(programs)) CheckFolder(programs);
            if (Directory.Exists(root)) CheckFolder(root);
            var old = InstalledVersion(current);
            if (old != null && old >= version)
                throw new IOException($"已安装 MiTVCast {old.ToString(3)}，无需重复安装或降级。\n\n{current}");
            using var running = CheckRunning(old == null ? null : Path.Combine(current, Exe));
            // Starting with 1.8.1 a profile is expected even with discovery off.
            // Never mistake a missing profile during an upgrade for a first run.
            string? profile = old != null && old >= new Version(1, 8, 1) ? UpgradeProfile.Capture() : null;
            void CheckProfile()
            {
                if (profile != null) UpgradeProfile.Verify(profile, UpgradeProfile.Capture());
            }
            if (!InstallOptions.Ask(title, current, old, version, running != null, out var desktop)) return;
            if (desktop != null && (running != null || DesktopNetwork.HasGrant))
                throw new IOException("如需更改已有桌面授权，请在 MiTVCast 内核对网络。");

            CheckFolder(Directory.CreateDirectory(programs).FullName);
            CheckFolder(Directory.CreateDirectory(root).FullName);
            string stage = Path.Combine(root, "Setup-" + Guid.NewGuid().ToString("N"));
            if (Directory.Exists(stage)) throw new IOException("安装暂存目录已存在。");
            CheckFolder(Directory.CreateDirectory(stage).FullName);
            try
            {
                using var stream = assembly.GetManifestResourceStream("MiTVCast.zip") ?? throw new IOException("缺少应用程序包。");
                Extract(stream, stage, version);
                CheckProfile();
                // The existing session can stay connected until the package is ready.
                // Only the user can exit the app. A timeout or cancel discards staging.
                if (running != null && !running.HasExited && !InstallOptions.WaitForExit(title, running)) return;
                CheckFolder(programs);
                CheckFolder(root);
                if (InstalledVersion(current) != old || InstalledVersion(stage) != version)
                    throw new IOException("安装目录已变化，请重新运行安装程序。");
                RequireClosed();
                CheckProfile();
                string backup = Path.Combine(root, "Previous-" + Guid.NewGuid().ToString("N"));
                string? warning = null;
                Replace(stage, current, old == null ? null : backup, directory =>
                {
                    bool granted = false;
                    string? expected = profile;
                    if (desktop != null)
                    {
                        if (DesktopNetwork.HasGrant) throw new IOException("桌面授权已变化，请重试。");
                        CheckProfile();
                        string? requested = profile == null ? null : UpgradeProfile.Token(
                            PeerSettings.Read(UpgradeProfile.SettingsFile, requireExisting: true), desktop.Id);
                        try { desktop.Allow(); granted = true; expected = requested; }
                        catch (Exception ex) { warning = "本次未增加桌面授权。" + ex.Message; }
                    }
                    try
                    {
                        if (!Launch(directory, expected)) warning += UpgradeProfile.StillStarting;
                    }
                    catch
                    {
                        if (granted && DesktopNetwork.ReadSavedId() == desktop!.Id) DesktopNetwork.Disable();
                        throw;
                    }
                });
                if (warning != null) MessageBox.Show(warning,
                    title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                // Only remove our own known staged files, never the old installation or unrelated files.
                try
                {
                    if (Directory.Exists(stage))
                    {
                        CheckFolder(stage);
                        foreach (string name in Files) File.Delete(Path.Combine(stage, name));
                        Directory.Delete(stage);
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    // Only one verified installation may stay open during preparation.
    private static Process? CheckRunning(string? expected)
    {
        var processes = Process.GetProcessesByName("MiTVCast");
        Process? keep = null;
        try
        {
            var active = processes.Where(p => !p.HasExited).ToArray();
            if (active.Length == 0) return null;
            if (expected == null || active.Length != 1 ||
                !string.Equals(active[0].MainModule?.FileName, expected, StringComparison.OrdinalIgnoreCase))
                throw new IOException("请先完全退出 MiTVCast，再重新运行安装程序。\n\n若已关闭窗口，请右键任务栏托盘中的 MiTVCast，选择「完全退出」。");
            if (!UpgradeContext.Matches(active[0]))
                throw new IOException("无法确认旧版与安装程序使用相同的 Windows 用户和应用环境。已停止升级，请从同一用户的文件资源管理器启动安装程序。");
            keep = active[0];
            return keep;
        }
        finally
        {
            foreach (var process in processes) if (process != keep) process.Dispose();
        }
    }

    private static void RequireClosed() => CheckRunning(null);

    private static void CheckFolder(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("安装目录必须是本地文件夹，不能使用链接或目录联接。");
    }

    private static Version? InstalledVersion(string directory)
    {
        if (!Directory.Exists(directory)) return null;
        CheckFolder(directory);
        foreach (string file in Directory.EnumerateFileSystemEntries(directory))
            if (!Files.Contains(Path.GetFileName(file), StringComparer.OrdinalIgnoreCase) ||
                (File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("安装目录中有其他文件或链接，未替换任何内容。请先移走额外文件。\n\n" + directory);
        string exe = Path.Combine(directory, Exe);
        if (!File.Exists(exe) || !File.Exists(exe + ".config"))
            throw new IOException("此目录不是完整的 MiTVCast 安装，未替换任何内容。\n\n" + directory);
        var app = AssemblyName.GetAssemblyName(exe);
        if (app.Name != "MiTVCast" || app.Version == null || app.Version.Major < 1) throw new IOException("无法确认原程序身份。");
        return app.Version;
    }

    private static void Extract(Stream stream, string stage, Version expected)
    {
        var missing = new HashSet<string>(Files, StringComparer.Ordinal);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        byte[] buffer = new byte[65536];
        foreach (var entry in zip.Entries)
        {
            if (!missing.Remove(entry.FullName) || entry.Length < 1 ||
                entry.Length > (entry.FullName == "ffmpeg.exe" ? 256 : 16) * 1024 * 1024)
                throw new IOException("安装包内容有误。");
            using var source = entry.Open();
            using var dest = new FileStream(Path.Combine(stage, entry.FullName), FileMode.CreateNew, FileAccess.Write);
            int n;
            while ((n = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (dest.Position + n > entry.Length) throw new IOException("解压长度异常。");
                dest.Write(buffer, 0, n);
            }
            if (dest.Position != entry.Length) throw new IOException("安装包内容不完整。");
        }
        missing.Remove("README.txt");
        if (missing.Count != 0 || InstalledVersion(stage) != expected)
            throw new IOException("安装包缺少必要文件或程序版本不匹配。");
    }

    private static void Replace(string stage, string current, string? backup, Action<string> launch)
    {
        if (backup != null) Directory.Move(current, backup);
        bool moved = false;
        try
        {
            Directory.Move(stage, current);
            moved = true;
            launch(current);
        }
        catch (Exception ex)
        {
            try
            {
                if (moved) Directory.Move(current, stage);
                if (backup != null) Directory.Move(backup, current);
            }
            catch (Exception restore)
            {
                throw new IOException("无法完成安装，请检查安装目录。" +
                    (backup == null ? "" : "\n旧版保留在 " + backup) + "\n" + restore.Message, ex);
            }
            throw new IOException((backup == null ? "安装未完成。" : "升级未完成，已恢复旧版。") + "\n" + ex.Message, ex);
        }
    }

    private static bool Launch(string directory, string? profile)
    {
        if (profile != null)
            return UpgradeProfile.StartVerified(Path.Combine(directory, Exe), "--setup-peers", profile);
        using var app = Process.Start(new ProcessStartInfo(Path.Combine(directory, Exe), "--setup-peers")
            { WorkingDirectory = directory, UseShellExecute = false }) ?? throw new IOException("未能启动 MiTVCast。");
        if (app.WaitForExit(2000) && app.ExitCode != 0) throw new IOException("MiTVCast 未能正常启动。");
        return true;
    }
}
