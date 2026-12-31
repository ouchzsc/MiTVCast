using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace MiTVCast;

public partial class MainWindow
{
    private PeerHost? peers;
    private PeerWindow? peerWindow;
    private Forms.NotifyIcon? tray;
    private bool peerUpdating, quitting, trayExplained;
    private DesktopShare? desktopShare;
    private string updateReport = "";
    private DateTime checkAfter, updateAfter;
    private Task<string?>? lastCheck;

    internal void PrepareForUpdateExit() => quitting = true;

    private void ConfigurePeers()
    {
        peers = new PeerHost(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MiTVCast", "peers.bin"), HandlePeerAsync);
        var args = Environment.GetCommandLineArgs().Skip(1).ToArray();
        ContentRendered += FirstRender;
        void FirstRender(object? sender, EventArgs argsIgnored)
        {
            ContentRendered -= FirstRender;
            try
            {
                peers.Restore();
                RenderTray();
                if (args.Contains("--setup-peers")) ShowPeers(this, new RoutedEventArgs());
                else if (args.Contains("--background") && tray != null) Hide();
                if (args.Contains("--updated") && peers.Enabled && PeerLogin.Enabled) PeerLogin.Set(true);
            }
            catch (Exception ex) { Message("无法恢复电脑互控。" + ex.Message); }
        }
        Closing += (_, e) =>
        {
            if (quitting || tray == null || peers?.Enabled != true || Application.Current?.Dispatcher.HasShutdownStarted == true) return;
            e.Cancel = true;
            peerWindow?.Close();
            Hide();
            if (!trayExplained)
            {
                trayExplained = true;
                tray.ShowBalloonTip(3500, "MiTVCast 仍在运行", "电脑互控已开启。右键此图标可关闭互控或完全退出。",
                    Forms.ToolTipIcon.Info);
            }
        };
    }

    internal void StopDesktop() => desktopShare?.Stop();

    private async Task<string> ShareDesktopAsync(string sender)
    {
        if (peers == null || peerUpdating || desktopShare != null || tray == null)
            throw new IOException("Windows 正在处理其他操作或已有桌面连接。");
        if (!MediaTools.Available) throw new IOException("请在 Windows 安装含 FFmpeg 的完整版。");
        var device = peers.Devices.FirstOrDefault(d => d.Id == sender);
        if (device?.Address == null || device.Platform != "Mac" || !peers.CanShareWith(sender, device.Address))
            throw new IOException("请在 Mac 刷新电脑列表后重试。");
        var share = new DesktopShare(peers, device, () =>
        {
            desktopShare = null;
            if (tray != null) tray.Text = "MiTVCast · 电脑互控已开启";
        });
        desktopShare = share;
        try
        {
            var offer = await share.OpenAsync();
            if (tray != null) tray.Text = "MiTVCast · 远程桌面会话";
            return offer;
        }
        catch (Exception ex)
        {
            share.Stop();
            if (ex is IOException) throw;
            throw new IOException("无法建立桌面会话，请检查 Windows 端的网络及共享状态。", ex);
        }
    }

    private void ShowPeers(object sender, RoutedEventArgs e)
    {
        if (peers == null) return;
        if (peerWindow == null)
        {
            peerWindow = new PeerWindow(this, peers, RenderTray);
            peerWindow.Closed += (_, _) => peerWindow = null;
            peerWindow.Show();
        }
        if (peerWindow.WindowState == WindowState.Minimized) peerWindow.WindowState = WindowState.Normal;
        peerWindow.Activate();
        peers.Discover();
    }

    private void Reveal()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void RenderTray()
    {
        bool enabled = peers?.Enabled == true;
        PeersButton.Foreground = (Brush)FindResource(enabled ? "Mint" : "Muted");
        PeersButton.ToolTip = enabled ? "局域网电脑默认可控制和更新本机 MiTVCast。关闭窗口后将在系统托盘运行。" : "电脑互控已关闭";
        if (!enabled) { RemoveTray(); return; }
        if (tray != null) return;
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开 MiTVCast", null, (_, _) => Reveal());
        menu.Items.Add("电脑互控", null, (_, _) => { Reveal(); ShowPeers(this, new RoutedEventArgs()); });
        menu.Items.Add("断开远程桌面", null, (_, _) => StopDesktop());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("完全退出", null, (_, _) => { quitting = true; Close(); });
        tray = new Forms.NotifyIcon
        {
            Text = "MiTVCast · 电脑互控已开启",
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Forms.Application.ExecutablePath),
            ContextMenuStrip = menu,
            Visible = true
        };
        tray.DoubleClick += (_, _) => Reveal();
    }

    private void RemoveTray()
    {
        if (tray == null) return;
        tray.Visible = false;
        tray.Icon?.Dispose();
        tray.ContextMenuStrip?.Dispose();
        tray.Dispose();
        tray = null;
    }

    private void DisposePeers()
    {
        StopDesktop();
        peers?.Dispose();
        RemoveTray();
    }

    private async Task<string> HandlePeerAsync(string sender, string op)
    {
        if (peers?.Enabled != true || lifetime.IsCancellationRequested) throw new IOException("互控已关闭。");
        switch (op)
        {
            case "desk1": return await ShareDesktopAsync(sender);
            case "status":
                var version = typeof(MainWindow).Assembly.GetName().Version.ToString(3);
                string state = playback == null ? "未投屏" : playback.State == PlaybackState.Paused ? "已暂停" :
                    playback.State == PlaybackState.Playing ? "正在播放" : "正在连接";
                return $"Windows {version} · {state}" + (updateReport == "" ? "" : " · " + updateReport);
            case "show":
                Reveal();
                return "已显示 MiTVCast 窗口";
            case "check":
                if (peerUpdating) return updateReport;
                try
                {
                    // Share the same release lookup across every requesting computer, including
                    // requests arriving during a failed/slow network operation.
                    if (lastCheck == null || DateTime.UtcNow >= checkAfter && lastCheck.IsCompleted)
                    {
                        checkAfter = DateTime.UtcNow.AddMinutes(2);
                        lastCheck = PeerUpdater.CheckAsync();
                    }
                    string? next = await lastCheck;
                    return next == null ? "已是最新版本" : "可更新至 " + next;
                }
                catch { throw new IOException("未能检查更新，请确认对方可以连接 GitHub。"); }
            case "update":
                if (peerUpdating) return updateReport;
                if (!CanRestart(sender)) throw new IOException("请等投屏、远程桌面或当前操作结束后再更新。");
                if (DateTime.UtcNow < updateAfter) return updateReport + " · 2 分钟内不重复检查";
                updateAfter = DateTime.UtcNow.AddMinutes(2);
                peerUpdating = true;
                updateReport = "正在检查并下载更新";
                _ = UpgradeAsync(sender);
                return updateReport;
        }
        if (busy || dragging || peerUpdating) throw new IOException("对方正在处理其他操作，请稍后再试。");
        switch (op)
        {
            case "play":
                if (playback != null) throw new IOException("正在投屏。暂停后请使用「继续」。");
                if (!CastButton.IsEnabled || Target == null || libraryMovie != null)
                    throw new IOException("请先在对方电脑上选择本地视频和电视。");
                await BeginAsync(Target);
                if (playback == null) throw new IOException("投屏未启动，请检查电视连接。");
                return "已开始投屏";
            case "pause":
            case "resume":
                if (playback?.State is not (PlaybackState.Playing or PlaybackState.Paused))
                    throw new IOException("对方没有可控制的投屏。");
                var desired = op == "pause" ? PlaybackState.Paused : PlaybackState.Playing;
                if (playback.State != desired) await ControlAsync(p => p.ToggleAsync());
                if (playback?.State != desired) throw new IOException("电视未确认播放状态。");
                return op == "pause" ? "已暂停" : "正在播放";
            case "stop":
                if (playback == null) return "对方未投屏";
                await ControlAsync(p => p.StopAsync(), true);
                if (Warning.Visibility == Visibility.Visible) throw new IOException("已结束传送，但电视未确认停止。");
                return "已停止投屏";
            default: throw new IOException("不支持此操作。");
        }
    }

    private bool CanRestart(string sender) => !lifetime.IsCancellationRequested && peers?.AllowsUpdate(sender) == true &&
        playback == null && inspecting == null && !busy && !dragging && desktopShare == null;

    private async Task UpgradeAsync(string sender)
    {
        try { updateReport = await PeerUpdater.InstallAsync(() => CanRestart(sender)); }
        catch (Exception ex)
        {
            updateReport = "更新失败，请在本机查看提示";
            if (!lifetime.IsCancellationRequested) Message("电脑互控更新失败。" + ex.Message);
        }
        finally { peerUpdating = false; }
    }
}

// Only the local settings window can enable login start. Updates can migrate an existing entry.
internal static class PeerLogin
{
    private const string PathKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Entry = "MiTVCast-Peer";
    private static bool Mine(string? text) => text != null && text.StartsWith("\"", StringComparison.Ordinal)
        && text.EndsWith("\\MiTVCast.exe\" --background", StringComparison.OrdinalIgnoreCase);
    public static bool Enabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(PathKey);
            return Mine(key?.GetValue(Entry) as string);
        }
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(PathKey);
        var previous = key.GetValue(Entry);
        if (previous != null && !Mine(previous as string))
            throw new IOException("已存在同名登录项，请先检查系统启动应用设置。");
        if (!enabled) { key.DeleteValue(Entry, false); return; }
        var path = Path.GetFullPath(Forms.Application.ExecutablePath);
        var roots = new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86 };
        if (!roots.Select(Environment.GetFolderPath).Where(r => r.Length > 0).Any(r =>
            path.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase)) || !Mine($"\"{path}\" --background"))
            throw new IOException("请先将整个应用目录放入个人目录 %LOCALAPPDATA%\\Programs，再从那里启动并启用此项。");
        key.SetValue(Entry, $"\"{path}\" --background", RegistryValueKind.String);
    }
}
