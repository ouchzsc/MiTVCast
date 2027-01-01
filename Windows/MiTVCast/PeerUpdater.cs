using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;

namespace MiTVCast;

// Both release sources must specify the exact archive length and SHA-256.
internal sealed class PeerRelease
{
    internal const string Endpoint = "https://api.github.com/repos/ouchzsc/MiTVCast/releases/latest";
    internal const int MaxBytes = LanRelease.MaxBytes;
    internal readonly string Number, Url;
    internal readonly int Size;
    private readonly string digest;
    private readonly bool audio;

    private PeerRelease(string number, string url, int size, string digest, bool audio)
    {
        Number = number;
        Url = url;
        Size = size;
        this.digest = digest;
        this.audio = audio;
    }

    private static Version Parse(string text)
    {
        string[] parts = text.Split('.');
        if (parts.Length is < 2 or > 3 || parts.Any(p => !ushort.TryParse(p, out ushort n) || n.ToString() != p))
            throw new IOException("无法识别正式版版本号。");
        return new Version(parts.Length == 2 ? text + ".0" : text);
    }

    internal static PeerRelease? Offline(LanRelease offer, Version current)
    {
        if (!offer.IsTrusted) throw new IOException("局域网更新包的发布签名无效。");
        return offer.IsNewerThan(current)
            ? new PeerRelease(offer.Number, "", offer.Size, offer.Digest, audio: true) : null;
    }

    internal static PeerRelease? Select(string json, Version current, bool audio)
    {
        var parser = new JavaScriptSerializer { MaxJsonLength = 1024 * 1024, RecursionLimit = 16 };
        if (parser.DeserializeObject(json) is not Dictionary<string, object> data ||
            !data.TryGetValue("draft", out var draft) || draft is not false ||
            !data.TryGetValue("prerelease", out var preview) || preview is not false ||
            !data.TryGetValue("tag_name", out var raw) || raw is not string tag || !tag.StartsWith("v", StringComparison.Ordinal) ||
            !data.TryGetValue("assets", out var assets) || assets is not object[] items)
            throw new IOException("无法识别 MiTVCast 正式版信息。");
        var version = Parse(tag.Substring(1));
        if (version <= new Version(current.Major, current.Minor, Math.Max(0, current.Build))) return null;
        const string prefix = "MiTVCast-Windows-";
        string suffix = audio ? "-FFmpeg.zip" : ".zip";
        var candidates = items.OfType<Dictionary<string, object>>().Where(item =>
            item.TryGetValue("name", out var file) && file is string n && n.StartsWith(prefix, StringComparison.Ordinal) &&
            n.EndsWith(suffix, StringComparison.Ordinal) && (audio || !n.EndsWith("-FFmpeg.zip", StringComparison.Ordinal))).ToArray();
        // If only the full build is distributed, the direct edition can still be upgraded.
        if (!audio && candidates.Length == 0) return Select(json, current, true);
        if (candidates.Length != 1) throw new IOException("未找到唯一的 Windows 版安装包。");
        var asset = candidates[0];
        string name = (string)asset["name"];
        string number = name.Substring(prefix.Length, name.Length - prefix.Length - suffix.Length);
        string url = "https://github.com/ouchzsc/MiTVCast/releases/download/" + tag + "/" + name;
        if (Parse(number) != version || !asset.TryGetValue("browser_download_url", out var link) || link as string != url ||
            !asset.TryGetValue("size", out var size) || size is not int length || length is < 1 or > MaxBytes ||
            !asset.TryGetValue("digest", out var hash) || hash is not string sha || sha.Length != 71 ||
            !sha.StartsWith("sha256:", StringComparison.Ordinal) || sha.Skip(7).Any(c => !"0123456789abcdef".Contains(c)))
            throw new IOException("Windows 版的版本号、下载地址或 SHA-256 信息无效。");
        return new PeerRelease(number, url, length, sha.Substring(7), audio);
    }

    internal void Verify(byte[] zip)
    {
        using var sha = SHA256.Create();
        if (zip.Length != Size || BitConverter.ToString(sha.ComputeHash(zip)).Replace("-", "").ToLowerInvariant() != digest)
            throw new IOException("更新包的长度或 SHA-256 校验失败，原程序未改动。");
    }

    internal string Stage(byte[] zip, string directory, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Verify(zip);
        using var archive = new ZipArchive(new MemoryStream(zip, writable: false), ZipArchiveMode.Read);
        var required = new HashSet<string>(StringComparer.Ordinal) { "MiTVCast.exe", "MiTVCast.exe.config" };
        if (audio) required.UnionWith(new[] { "ffmpeg.exe", "FFmpeg-license.txt", "imageio-ffmpeg-LICENSE.txt" });
        var allowed = new HashSet<string>(required, StringComparer.Ordinal) { "sample.mp4", "README.txt" };
        byte[] buffer = new byte[65536];
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (!allowed.Remove(entry.FullName) || entry.Length < 1 ||
                entry.Length > (entry.FullName == "ffmpeg.exe" ? 256 : 16) * 1024 * 1024)
                throw new IOException("更新包包含重复、超大或未识别的文件。");
            required.Remove(entry.FullName);
            using var input = entry.Open();
            using var output = new FileStream(Path.Combine(directory, entry.FullName), FileMode.CreateNew, FileAccess.Write);
            int count;
            while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                if (output.Position + count > entry.Length) throw new IOException("解压长度异常。");
                output.Write(buffer, 0, count);
            }
            if (output.Position != entry.Length) throw new IOException("安装文件不完整。");
        }
        if (required.Count != 0) throw new IOException("更新包缺少必要文件。");
        string exe = Path.Combine(directory, "MiTVCast.exe");
        var app = AssemblyName.GetAssemblyName(exe);
        var version = Parse(Number);
        if (app.Name != "MiTVCast" || app.Version != new Version(version.Major, version.Minor, version.Build, 0) ||
            !IsX64(exe) || (audio && !IsX64(Path.Combine(directory, "ffmpeg.exe"))))
            throw new IOException("Windows 版程序名称、架构或版本与发布信息不符。");
        return exe;
    }

    private static bool IsX64(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        if (reader.ReadUInt16() != 0x5A4D) return false;
        reader.BaseStream.Position = 0x3c;
        int header = reader.ReadInt32();
        if (header < 64 || header > reader.BaseStream.Length - 6) return false;
        reader.BaseStream.Position = header;
        return reader.ReadUInt32() == 0x4550 && reader.ReadUInt16() == 0x8664;
    }
}

// The local HTTP server is an untrusted transport. The source is the IP
// observed on MC2. The peer never supplies a URL, file path or launch arguments.
internal sealed class PeerLanUpdate
{
    internal readonly string Url;
    internal readonly PeerRelease? Release;
    internal volatile string Status = "已核对局域网更新包发布签名";
    internal string Failure = "请检查 Windows 当前安装目录和普通用户权限";

    internal PeerLanUpdate(IPAddress source, LanRelease offer)
    {
        Release = PeerRelease.Offline(offer, typeof(PeerUpdater).Assembly.GetName().Version!);
        Url = SourceUrl(source, offer);
    }

    internal static string SourceUrl(IPAddress source, LanRelease offer)
    {
        var b = source.GetAddressBytes();
        if (b.Length != 4 || !(b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 ||
            b[0] == 192 && b[1] == 168))
            throw new IOException("局域网更新地址无效。");
        return FormattableString.Invariant($"http://{source}:{offer.Port}/{offer.Token.ToString("D").ToUpperInvariant()}/video.zip");
    }

    internal void Receiving(string version, int percent) =>
        Status = $"正在从 Mac 接收局域网更新 {version} · {percent}%";
}

internal static class PeerUpdater
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromMinutes(3)
    };
    private static readonly HttpClient Direct = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false, UseDefaultCredentials = false,
        AutomaticDecompression = DecompressionMethods.None
    }) { Timeout = TimeSpan.FromMinutes(3) };
    private static bool installing;

    internal static Task<byte[]> FetchAsync(string url, int limit, bool asset) =>
        FetchAsync(Client, url, limit, asset, CancellationToken.None);

    private static async Task<byte[]> FetchAsync(HttpClient client, string url, int limit, bool asset,
        CancellationToken token, Action<int>? transfer = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(url == PeerRelease.Endpoint ? 20 : 180));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("MiTVCast-Windows");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (client == Client && asset && response.StatusCode == HttpStatusCode.Redirect && response.Headers.Location is Uri redirect &&
            redirect.IsAbsoluteUri && redirect.Scheme == "https" && redirect.IsDefaultPort && redirect.UserInfo == "" &&
            redirect.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com")
            return await FetchAsync(redirect.AbsoluteUri, limit, false).ConfigureAwait(false);
        try { return await ReadBodyAsync(response, limit, timeout.Token, transfer).ConfigureAwait(false); }
        catch (Exception) when (timeout.IsCancellationRequested) { throw new OperationCanceledException(timeout.Token); }
    }

    internal static async Task<byte[]> ReadBodyAsync(HttpResponseMessage response, int limit,
        CancellationToken token, Action<int>? transfer)
    {
        token.ThrowIfCancellationRequested();
        // VideoServer sends an exact length and no content/transfer encoding.
        if (transfer != null && (response.StatusCode != HttpStatusCode.OK ||
            response.Content.Headers.ContentLength != limit || response.Headers.TransferEncoding.Any() ||
            response.Content.Headers.ContentEncoding.Any()))
            throw new IOException("局域网更新响应或文件长度不符合正式版信息。");
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > limit)
            throw new IOException("无法从 GitHub 读取正式版，请稍后重试。");
        using var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var cancel = token.Register(input.Dispose);
        using var data = transfer == null ? new MemoryStream() : new MemoryStream(limit);
        var block = new byte[65536];
        int n, previous = -1;
        while ((n = await input.ReadAsync(block, 0, block.Length, token).ConfigureAwait(false)) > 0)
        {
            token.ThrowIfCancellationRequested();
            if (data.Length + n > limit) throw new IOException("更新数据超过允许长度。");
            data.Write(block, 0, n);
            if (transfer != null)
            {
                int percent = (int)(data.Length * 100 / limit);
                if (previous != percent) transfer(previous = percent);
            }
        }
        token.ThrowIfCancellationRequested();
        if (transfer == null) return data.ToArray();
        if (data.Length != limit) throw new IOException("局域网更新包接收不完整。");
        return data.GetBuffer();
    }

    private static async Task<PeerRelease?> LatestAsync()
    {
        byte[] bytes = await FetchAsync(PeerRelease.Endpoint, 1024 * 1024, false).ConfigureAwait(false);
        return PeerRelease.Select(Encoding.UTF8.GetString(bytes), typeof(PeerUpdater).Assembly.GetName().Version!, MediaTools.Available);
    }

    public static async Task<string?> CheckAsync() => (await LatestAsync())?.Number;

    private static string InstallRoot
    {
        get
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (local.Length == 0 || !Path.IsPathRooted(local) || local.StartsWith(@"\\", StringComparison.Ordinal))
                throw new IOException("需要本机个人应用目录才能安装更新。");
            using var user = WindowsIdentity.GetCurrent();
            if (new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
                throw new IOException("请使用普通权限启动 MiTVCast 后再更新。");
            string programs = Path.Combine(local, "Programs");
            string root = Path.Combine(programs, "MiTVCast");
            CheckDirectory(local);
            CheckDirectory(Directory.CreateDirectory(programs).FullName);
            CheckDirectory(Directory.CreateDirectory(root).FullName);
            return root;
        }
    }

    private static void CheckDirectory(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("更新目录不能使用链接或目录联接。");
    }

    // Never move unrelated data out of an existing Current folder, even for a portable install.
    private static void CheckCurrent(string current, string? running)
    {
        if (!Directory.Exists(current)) return;
        CheckDirectory(current);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "MiTVCast.exe", "MiTVCast.exe.config", "ffmpeg.exe", "README.txt", "sample.mp4",
            "FFmpeg-license.txt", "imageio-ffmpeg-LICENSE.txt"
        };
        if (!string.Equals(Path.Combine(current, "MiTVCast.exe"), running, StringComparison.OrdinalIgnoreCase) ||
            Directory.EnumerateFileSystemEntries(current).Any(f => !known.Contains(Path.GetFileName(f)) ||
            (File.GetAttributes(f) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0))
            throw new IOException("Current 中有其他文件或版本，请从个人安装目录启动并移走额外文件后再更新。");
    }

    // Bind the handoff to exactly the files extracted from the verified archive.
    private static string Snapshot(string folder)
    {
        CheckDirectory(folder);
        using var sha = SHA256.Create();
        using var contents = new MemoryStream();
        using var writer = new BinaryWriter(contents, Encoding.UTF8, leaveOpen: true);
        foreach (string file in Directory.EnumerateFileSystemEntries(folder).OrderBy(f => f, StringComparer.Ordinal))
        {
            if ((File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("更新文件已被改动。");
            writer.Write(Path.GetFileName(file));
            using var input = File.OpenRead(file);
            writer.Write(sha.ComputeHash(input));
        }
        writer.Flush();
        return BitConverter.ToString(sha.ComputeHash(contents.ToArray())).Replace("-", "");
    }

    private static Process Launch(string file, string arguments) => Process.Start(new ProcessStartInfo(file, arguments)
    {
        UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(file)
    }) ?? throw new IOException("未能启动 MiTVCast。");

    public static async Task<string> InstallAsync(Func<bool> canRestart, Func<string> profileToken, PeerLanUpdate? lan = null,
        CancellationToken token = default)
    {
        void Recheck()
        {
            token.ThrowIfCancellationRequested();
            if (!canRestart()) throw new IOException("状态已变化，已取消更新。");
        }

        Application.Current.Dispatcher.VerifyAccess();
        if (installing) throw new IOException("已在更新 MiTVCast。");
        token.ThrowIfCancellationRequested();
        if (!canRestart()) throw new IOException("正在投屏或未授权，请稍后重试。");
        installing = true;
        string? stage = null;
        bool handedOff = false;
        try
        {
            var release = lan == null ? await LatestAsync() : lan.Release;
            if (release == null) return lan == null ? "已是最新正式版" : "当前版本无需升级";
            string root = InstallRoot;
            CheckCurrent(Path.Combine(root, "Current"), typeof(PeerUpdater).Assembly.Location);
            byte[] bytes;
            if (lan == null) bytes = await FetchAsync(release.Url, release.Size, true);
            else
            {
                Recheck();
                lan.Failure = "无法从 Mac 接收完整更新包，请检查局域网连接和文件长度";
                lan.Receiving(release.Number, 0);
                bytes = await FetchAsync(Direct, lan.Url, release.Size, false, token,
                    percent => lan.Receiving(release.Number, percent));
                Recheck();
                lan.Status = "正在校验局域网更新 " + release.Number;
                lan.Failure = "无法在 Windows 创建更新目录，请检查可用空间和权限";
            }
            string directory = Path.Combine(root, "Update-" + Guid.NewGuid().ToString("N"));
            if (Directory.Exists(directory)) throw new IOException("更新目录已存在。");
            string next = Directory.CreateDirectory(Path.Combine(directory, "Next")).FullName;
            stage = directory;
            if (lan != null) lan.Failure = "更新包 SHA-256、文件或版本校验未通过，原程序未改动";
            var (exe, snapshot) = await Task.Run(() => (release.Stage(bytes, next, token), Snapshot(next)), token);
            Recheck();
            if (lan != null)
            {
                lan.Status = "正在准备重启至 MiTVCast " + release.Number;
                lan.Failure = "Windows 未能准备更新程序，原程序未改动";
            }

            // A separate, verified copy can rename both folders once this process has released its files.
            string helper = Path.Combine(directory, "MiTVCast.exe");
            File.Copy(exe, helper);
            File.Copy(exe + ".config", helper + ".config");
            using var self = Process.GetCurrentProcess();
            if (lan != null) lan.Failure = "请检查原有设备身份和桌面授权，旧版仍在运行";
            string profile = profileToken();
            UpgradeProfile.Verify(profile, UpgradeProfile.Capture());
            using var worker = Launch(helper, "--finish-update " + self.Id + " " + snapshot + " " + profile);
            string ready = Path.Combine(directory, "ready");
            for (int i = 0; i < 100 && !worker.HasExited && !File.Exists(ready); i++) await Task.Delay(100, token);
            if (worker.HasExited || !File.Exists(ready)) throw new IOException("更新程序未准备好，旧版仍在运行。");
            Recheck();
            UpgradeProfile.Verify(profile, profileToken());
            UpgradeProfile.Verify(profile, UpgradeProfile.Capture());
            File.WriteAllText(Path.Combine(directory, "commit"), "");
            handedOff = true;
            (Application.Current.MainWindow as MainWindow)?.PrepareForUpdateExit();
            Application.Current.Shutdown();
            return $"正在重启至 MiTVCast {release.Number}";
        }
        finally
        {
            if (!handedOff && stage != null)
            {
                try { Directory.Delete(stage, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            if (!handedOff) installing = false;
        }
    }

    // The old process ID, package snapshot and optional profile digest cannot select
    // a folder, URL or executable. No additional service or persistent helper is needed.
    internal static bool FinishUpdate(string[] args)
    {
        if (args.Length is 2 or 3 && args[0] == "--updated" && Guid.TryParseExact(args[1], "N", out var idToClean))
            _ = CleanHelperAsync(idToClean);
        if (args.Length == 0 || args[0] != "--finish-update") return false;
        bool committed = false;
        try
        {
            if (args.Length is not (3 or 4) || !int.TryParse(args[1], out int pid) || pid <= 0 || args[2].Length != 64) return true;
            string root = InstallRoot;
            string directory = Path.GetDirectoryName(typeof(PeerUpdater).Assembly.Location)!;
            string id = Path.GetFileName(directory);
            if (!string.Equals(Path.GetDirectoryName(directory), root, StringComparison.OrdinalIgnoreCase) ||
                !id.StartsWith("Update-", StringComparison.Ordinal) || !Guid.TryParseExact(id.Substring(7), "N", out _)) return true;
            CheckDirectory(directory);
            string next = Path.Combine(directory, "Next");
            string current = Path.Combine(root, "Current");
            string previous = Path.Combine(root, "Previous-" + id.Substring(7));
            string exe = Path.Combine(current, "MiTVCast.exe");
            using var old = Process.GetProcessById(pid);
            using var self = Process.GetCurrentProcess();
            if (old.ProcessName != "MiTVCast" || pid == self.Id || !UpgradeContext.Matches(old)) return true;
            string? oldPath = old.MainModule?.FileName;
            CheckCurrent(current, oldPath);
            CheckDirectory(next);
            if (!File.Exists(Path.Combine(next, "MiTVCast.exe")) || File.Exists(Path.Combine(directory, "commit"))) return true;
            // The helper always comes from the new package. For a 1.9.1
            // parent, establish the baseline here while it is still running.
            string profile = UpgradeProfile.Capture();
            if (args.Length == 4) UpgradeProfile.Verify(args[3], profile);
            File.WriteAllText(Path.Combine(directory, "ready"), "");
            if (!old.WaitForExit(30000) || !File.Exists(Path.Combine(directory, "commit"))) return true;
            committed = true;
            bool movedOld = false, movedNew = false;
            try
            {
                CheckCurrent(current, oldPath);
                if (Snapshot(next) != args[2]) throw new IOException("更新文件已被改动。");
                UpgradeProfile.Verify(profile, UpgradeProfile.Capture());
                if (Directory.Exists(current))
                {
                    Directory.Move(current, previous);
                    movedOld = true;
                }
                Directory.Move(next, current);
                movedNew = true;
                if (!UpgradeProfile.StartVerified(exe, "--updated " + id.Substring(7), profile))
                    MessageBox.Show(UpgradeProfile.StillStarting, "MiTVCast", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch
            {
                if (movedNew) Directory.Move(current, next);
                if (movedOld) Directory.Move(previous, current);
                if (movedOld || File.Exists(exe) && string.Equals(exe, oldPath, StringComparison.OrdinalIgnoreCase))
                {
                    // An older build would create a fresh ID on missing settings.
                    CheckCurrent(current, oldPath);
                    UpgradeProfile.Verify(profile, UpgradeProfile.Capture());
                    Launch(exe, "--rollback").Dispose();
                }
                throw;
            }
        }
        catch (Exception ex)
        {
            if (!committed) return true; // The old app reports preflight failures and stays online.
            MessageBox.Show("更新未能完成，已保留旧版。\n" + ex.Message, "MiTVCast", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        return true;
    }

    // The helper cannot unlink its own executable on Windows. Remove only this
    // successful transaction's known helper files after the new window starts.
    private static async Task CleanHelperAsync(Guid id)
    {
        await Task.Delay(5000);
        try
        {
            string root = InstallRoot;
            string app = Path.Combine(root, "Current", "MiTVCast.exe");
            if (!string.Equals(app, typeof(PeerUpdater).Assembly.Location, StringComparison.OrdinalIgnoreCase)) return;
            string directory = Path.Combine(root, "Update-" + id.ToString("N"));
            CheckDirectory(directory);
            string[] names = { "ready", "commit", "MiTVCast.exe", "MiTVCast.exe.config" };
            if (names.Any(name => !File.Exists(Path.Combine(directory, name)))) return;
            using var sha = SHA256.Create();
            if (!sha.ComputeHash(File.ReadAllBytes(app)).SequenceEqual(sha.ComputeHash(
                File.ReadAllBytes(Path.Combine(directory, "MiTVCast.exe"))))) return;
            foreach (string name in names) File.Delete(Path.Combine(directory, name));
            Directory.Delete(directory, false);
        }
        catch (Exception) { /* A locked helper can be removed manually. Keep Previous for rollback. */ }
    }
}
