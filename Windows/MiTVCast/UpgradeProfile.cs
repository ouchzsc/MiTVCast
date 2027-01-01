using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MiTVCast;

// An upgrade can compare a profile, never recreate a missing identity, copy
// a private key to another directory, or reinstate a revoked desktop grant.
internal static class UpgradeProfile
{
    internal static string SettingsFile
    {
        get
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local) || !Path.IsPathRooted(local))
                throw new IOException("无法确定当前 Windows 用户的设置目录。");
            return Path.Combine(local, "MiTVCast", "peers.bin");
        }
    }

    internal static string Capture() =>
        Token(PeerSettings.Read(SettingsFile, requireExisting: true), DesktopNetwork.ReadSavedId());

    // Compare stable policy, not DPAPI ciphertext, IP address, version, or
    // replay counters. Network eligibility is always re-evaluated on connect.
    internal static string Token(PeerSettings settings, string? savedNetwork)
    {
        using var identity = PeerIdentity.Import(settings.Identity);
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data, Encoding.UTF8, leaveOpen: true);
        writer.Write("MiTVCast upgrade profile v1");
        writer.Write(identity.Id);
        writer.Write(settings.Enabled);
        writer.Write(savedNetwork ?? "");
        foreach (var limit in settings.Limits.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            writer.Write(limit.Key);
            writer.Write(limit.Value.AllowControl);
        }
        writer.Flush();
        using var sha = SHA256.Create();
        return PeerIdentity.Hex(sha.ComputeHash(data.ToArray()));
    }

    internal static void Verify(string expected, string actual)
    {
        if (expected.Length != 64 || !string.Equals(expected, actual, StringComparison.Ordinal))
            throw new IOException("升级前后的设备身份或授权不一致。请从原 Windows 用户和原安装环境重试。");
    }

    // The child acknowledges the actual restored profile. A process merely
    // staying alive for two seconds says nothing about the result of Restore.
    private const string ReadyName = "MITVCAST_UPGRADE_READY";
    private const string Prefix = @"Local\MiTVCast-Upgrade-";

    internal const string StillStarting = "新版仍在启动，尚未确认设备身份和授权。已保留旧版目录，请稍后查询状态。";

    internal static bool StartVerified(string exe, string arguments, string profile)
    {
        Verify(profile, Capture());
        string id = Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, Prefix + id, out bool created);
        if (!created) throw new IOException("无法创建升级确认事件。");
        var start = new ProcessStartInfo(exe, arguments + " " + profile)
        {
            WorkingDirectory = Path.GetDirectoryName(exe), UseShellExecute = false
        };
        start.EnvironmentVariables[ReadyName] = id;
        using var child = Process.Start(start) ?? throw new IOException("未能启动 MiTVCast。");
        // Never rename the installation out from under a live child.
        for (int i = 0; i < 120; i++)
        {
            if (ready.WaitOne(250)) return true;
            if (child.HasExited) throw new IOException("新版未能确认原设备身份和授权。");
        }
        return false;
    }

    internal static void ConfirmRestored()
    {
        string? id = Environment.GetEnvironmentVariable(ReadyName);
        Environment.SetEnvironmentVariable(ReadyName, null);
        if (!Guid.TryParseExact(id, "N", out _)) throw new IOException("缺少升级确认事件。");
        // A slow start may finish after the parent stopped waiting.
        if (EventWaitHandle.TryOpenExisting(Prefix + id, out var ready))
            using (ready) ready.Set();
    }
}
