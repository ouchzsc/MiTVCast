using System.IO;
using System.Windows;
using Forms = System.Windows.Forms;
using Option = MiTVCast.DeviceSettings.Option;

namespace MiTVCast;

public partial class MainWindow
{
    private PeerDevice? permissionTarget;

    private void OpenLocalSettings()
    {
        permissionTarget = null;
        bool fromShelf = Shelf.Visibility == Visibility.Visible;
        LocalSettings.ReturnHome.Content = fromShelf ? "‹  返回片库" : "‹  全部设备";
        LocalSettings.ReturnHome.ToolTip = fromShelf ? "返回片库  Esc" : "返回全部设备  Esc";
        LocalSettings.Open(false, HandleSetting);
        RefreshLocalSettings();
    }

    private void OpenDeviceDetails(PeerDevice peer)
    {
        permissionTarget = peer;
        LocalSettings.Open(true, HandleSetting);
        RefreshLocalSettings();
    }

    private bool StillOnline(PeerDevice peer) =>
        peers?.Enabled == true && peer.Online && peers.Devices.Any(d => ReferenceEquals(d, peer));

    private void RefreshLocalSettings()
    {
        if (LocalSettings?.Visibility != Visibility.Visible || lifetime.IsCancellationRequested) return;
        if (permissionTarget is { } device)
        {
            LocalSettings.RenderPeer(device, StillOnline(device), peers?.Granted(device.Id) ?? PeerAccess.None);
            return;
        }

        if (peers == null)
        {
            string name = cards.FirstOrDefault(c => c.Kind == HomeDeviceKind.Local)?.Name ?? localDeviceName;
            LocalSettings.RenderLocal(name, null, Sharing.Root, false, "尚未授权其他设备访问本机桌面。");
            return;
        }
        bool enabled = peers.Enabled;
        string status;
        try
        {
            status = desktopShare != null ? "正在共享本机桌面。可随时断开连接或撤销授权。" :
                DesktopNetwork.ReadSavedId() == null ? "尚未授权其他设备访问本机桌面。" :
                !enabled ? "已保存专用网络授权。互联关闭期间无法连接。" :
                "已保存专用网络授权。点击「桌面授权」核对当前网络或撤销授权。";
        }
        catch (IOException) { status = "无法读取桌面授权。请核对当前 Windows 账户。"; }
        LocalSettings.Desktop.Content = enabled && status.StartsWith("已保存专用网络授权", StringComparison.Ordinal) ?
            "管理桌面授权" : "桌面授权";
        LocalSettings.RenderLocal(peers.Name, desktopLibrary?.Root,
            Sharing.Root, enabled, status);
    }

    private void HandleSetting(Option option)
    {
        if (lifetime.IsCancellationRequested) return;
        switch (option)
        {
            case Option.Home:
                if (Shelf.Visibility == Visibility.Visible)
                {
                    LocalSettings.Visibility = Visibility.Collapsed;
                    if (IsActive) Shelf.SettingsButton.Focus();
                }
                else GoHome(this, new RoutedEventArgs());
                break;
            case Option.Help:
                ShowHelpOverlay();
                break;
            case Option.ClosePeer:
                permissionTarget = null;
                break;
            case Option.Folders:
                ShowFolderSettings();
                break;
            case Option.Desktop:
                ShowDesktopAccess();
                break;
            case Option.Link:
                ConfirmLinkChange();
                break;
            case Option.Advanced:
                ShowPeers(this, new RoutedEventArgs());
                break;
            case Option.PeerAdvanced:
                if (permissionTarget is { } peer && StillOnline(peer))
                {
                    LocalSettings.Back();
                    ShowPeers(this, new RoutedEventArgs());
                    peerWindow?.SelectPeer(peer.Id);
                }
                break;
            case Option.Control:
            case Option.Update:
                ChangePermission(option);
                break;
        }
    }

    private void ChangePermission(Option option)
    {
        if (peers == null || permissionTarget is not { } peer || !StillOnline(peer))
        {
            RefreshLocalSettings();
            return;
        }
        var original = peers.Granted(peer.Id);
        string name = peer.Name;
        PeerAccess next;
        if (option == Option.Control)
        {
            next = original == PeerAccess.None ? PeerAccess.Control : PeerAccess.None;
            if (next == PeerAccess.Control && MessageBox.Show(this,
                $"请核对「{name}」显示的设备 ID 为 {peer.ShortId}。\n\n" +
                "允许对方唤起本机窗口、控制投屏、浏览已共享的视频和检查更新？安装更新需单独授权。" +
                "若已授权当前网络访问桌面，允许控制的 Mac 也可连接本机桌面。",
                "允许控制本机", MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes) return;
        }
        else
        {
            if (original == PeerAccess.None) return;
            next = original == PeerAccess.Update ? PeerAccess.Control : PeerAccess.Update;
            if (next == PeerAccess.Update && MessageBox.Show(this,
                $"允许「{name}」(ID {peer.ShortId}) 请求安装本机 MiTVCast 更新？\n\n安装后应用会自动重启。投屏期间不会安装。",
                "允许更新本机", MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes) return;
        }

        // A consent dialog pumps dispatcher messages. Recheck identity and permissions after it closes.
        if (lifetime.IsCancellationRequested || permissionTarget != peer || !StillOnline(peer) ||
            peer.Name != name || peers.Granted(peer.Id) != original)
        {
            RefreshLocalSettings();
            LocalSettings.Report("设备或权限已变化，请重新核对。");
            return;
        }
        if (next == PeerAccess.None) StopDesktop();
        peers.Grant(peer, next);
        RefreshLocalSettings();
    }

    private void ConfirmLinkChange()
    {
        if (peers == null) return;
        bool enable = !peers.Enabled;
        LocalSettings.ShowPrompt(enable ? "开启局域网互联？" : "关闭局域网互联？",
            enable ? "已保存的共享目录、设备限制和桌面网络授权将继续生效。" :
                     "将断开当前远程桌面，暂停电脑和电视共享，关闭电脑互控和登录启动。已保存的设备限制与网络授权会保留。",
            enable ? "同一局域网内的电脑默认可以控制投屏、浏览共享视频和请求更新。请只在信任的网络中开启。" : null,
            (enable ? "开启互联" : "关闭互联", () =>
            {
                if (peers.Enabled == enable) throw new IOException("互联设置已变化，请重新核对。");
                if (!enable)
                {
                    StopDesktop();
                    if (PeerLogin.Enabled) PeerLogin.Set(false);
                }
                peers.Enable(enable);
                RenderTray();
                SetLibraryPaused(!enable);
                SettingsSaved(enable ? "局域网互联已开启。" : "局域网互联已关闭。");
            }));
    }

    private void SettingsSaved(string message)
    {
        LocalSettings.Back();
        RefreshLocalSettings();
        LocalSettings.Report(message);
    }

    private void ShowFolderSettings()
    {
        string? computer = desktopLibrary?.Root, tv = Sharing.Root;
        var choices = new List<(string, Action)>();
        if (peers?.Enabled == true && desktopLibrary != null)
        {
            if (tv != null && !string.Equals(tv, computer, StringComparison.OrdinalIgnoreCase))
                choices.Add(("向电脑共享电视所用的文件夹", () => ConfirmComputerFolder(tv)));
            choices.Add((computer == null ? "为电脑选择文件夹…" : "更换电脑共享文件夹…", PickComputerFolder));
        }
        choices.Add((tv == null ? "设置电视共享" : "管理电视共享", () =>
        {
            LocalSettings.Back();
            LocalSettings.Visibility = Visibility.Collapsed;
            OpenSharing(this, new RoutedEventArgs());
        }));
        string body = (computer == null ? "尚未向其他电脑共享视频。" : "电脑共享\n" + computer) +
            (tv == null ? "\n\n尚未向电视共享视频。" : "\n\n电视共享\n" + tv);
        if (peers?.Enabled != true) body += "\n\n共享已暂停，请先开启局域网互联。";
        LocalSettings.ShowPrompt("管理共享", body, null, computer == null ? null : ("停止电脑共享", () =>
        {
            if (desktopLibrary == null || desktopLibrary.Root != computer)
                throw new IOException("共享目录已变化，请返回后重新核对。");
            desktopLibrary.Stop();
            ReloadLocalShelf();
            SettingsSaved("已停止电脑共享。电视共享设置未变。");
        }), choices.ToArray());
    }

    private void PickComputerFolder()
    {
        using var picker = new Forms.FolderBrowserDialog
        {
            Description = "选择要与同网电脑共享的视频文件夹",
            ShowNewFolderButton = false,
            SelectedPath = desktopLibrary?.Root ?? Sharing.Root ?? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)
        };
        if (picker.ShowDialog(new DialogOwner(this)) != Forms.DialogResult.OK || lifetime.IsCancellationRequested) return;
        ConfirmComputerFolder(picker.SelectedPath);
    }

    private void ConfirmComputerFolder(string path)
    {
        var previous = desktopLibrary?.Root;
        LocalSettings.ShowPrompt("向电脑共享此文件夹？", path,
            "同一局域网内允许控制本机的电脑可以浏览和播放此目录及子目录中的视频，查看同名封面或缩略图。新电脑默认允许，可在设备详情中关闭。重启后会恢复共享。",
            ("共享此文件夹", () =>
            {
                if (peers?.Enabled != true || desktopLibrary == null || desktopLibrary.Root != previous)
                    throw new IOException("互联状态或共享目录已变化，请重新选择。");
                desktopLibrary.Share(path);
                ReloadLocalShelf();
                SettingsSaved("已向允许的电脑共享视频。电视共享设置未变。");
            }));
    }

    private void ReloadLocalShelf()
    {
        if (Shelf.Visibility != Visibility.Visible) return;
        if (shelfSource?.Kind == HomeDeviceKind.Local) LoadShelfRoot();
        else if (shelfSource == null) ShowSources();
    }

    private void ShowDesktopAccess()
    {
        var (state, candidate) = DesktopNetwork.Inspect(forSelection: true);
        bool saved = state != DesktopNetwork.Access.NotSaved;
        bool allowed = state == DesktopNetwork.Access.Authorized;
        var choices = new List<(string, Action)> { ("刷新网络", ShowDesktopAccess) };
        if (desktopShare != null) choices.Add(("断开本次连接", () =>
        {
            StopDesktop();
            SettingsSaved("已断开本次连接，保留网络授权。");
        }));
        if (saved && !allowed) choices.Add(("撤销原授权…", ConfirmDesktopRevocation));
        string body = candidate == null ? "请使用普通用户权限，连接单一的家庭 Wi-Fi 或有线专用网络后刷新。" :
            $"「{candidate.Name}」 · {candidate.Local} · Windows 专用网络";
        if (state == DesktopNetwork.Access.Unreadable)
            body = "无法读取或解密已保存的授权。请检查 Windows 账户和设置权限。确认不再需要原授权后，可撤销并重新选择。";
        else if (state == DesktopNetwork.Access.Mismatch)
            body += "\n\n当前网络或网卡与原授权不匹配。允许此网络将替换原授权。";
        else if (state == DesktopNetwork.Access.NoNetwork)
            body += "\n\n已保存的授权仍会在原网络和网卡上生效。";
        if (allowed && DesktopShare.LastRequestOffNetwork)
            body += "\n\n上次请求来自其他网段，请让 Mac 连接本机所在的家庭网络。";
        if (peers?.Enabled != true) body += "\n\n局域网互联已关闭。";
        if (!MediaTools.Available) body += "\n\n请安装含 FFmpeg 的完整版。";

        if (allowed)
        {
            LocalSettings.ShowPrompt("撤销桌面授权？", body + "\n\n撤销后将立即断开现有连接，再次授权前无法访问本机桌面。",
                null, ("撤销授权并断开", RevokeDesktop), choices.ToArray());
            return;
        }
        bool offer = candidate != null && peers?.Enabled == true && MediaTools.Available;
        LocalSettings.ShowPrompt(offer ? "允许访问你的 Windows 桌面？" : "桌面授权", body,
            offer ? "此网络上的设备（包括访客）都可能查看主屏并操作键鼠，连接时无需再次同意。只在信任的网络中开启。授权绑定当前网络和网卡，重新连接后继续生效。" : null,
            !offer ? null : ("允许此网络控制桌面", () =>
            {
                if (candidate == null || peers?.Enabled != true || !MediaTools.Available ||
                    DesktopNetwork.Inspect().State != state) throw new IOException("授权状态已变化，请刷新并重新核对。");
                StopDesktop();
                candidate.Allow(); // Also checks profile, adapter, network name, address and mask again.
                SettingsSaved("已允许此专用网络访问本机桌面。共享期间将持续显示提示。");
            }), choices.ToArray());
    }

    private void ConfirmDesktopRevocation() =>
        LocalSettings.ShowPrompt("撤销原桌面授权？", "将立即断开现有连接。再次授权前，任何网络都无法访问本机桌面。",
            null, ("撤销授权并断开", RevokeDesktop));

    private void RevokeDesktop()
    {
        StopDesktop();
        DesktopNetwork.Disable();
        SettingsSaved("已断开连接并撤销桌面授权。");
    }
}
