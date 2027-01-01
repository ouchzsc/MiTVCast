using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MiTVCast;

internal partial class PeerWindow : Window
{
    private readonly PeerHost host;
    private readonly Action updateTray;
    private bool rendering, waiting;
    internal bool ControlEnabled => host.Enabled;
    internal void StopDesktop() => ((MainWindow)Owner).StopDesktop();
    private string? selected;
    private PeerDevice? Device => Computers.SelectedItem as PeerDevice;

    public PeerWindow(MainWindow owner, PeerHost host, Action updateTray)
    {
        this.host = host;
        this.updateTray = updateTray;
        Owner = owner;
        InitializeComponent();
        Resources[typeof(Button)] = owner.FindResource(typeof(Button));
        LocalName.Text = "本机 · " + host.Name;
        LocalName.ToolTip = host.Name;
        LocalId.Text = "ID " + host.ShortId;
        LocalVersion.Text = MainWindow.VersionLabel;
        Closed += (_, _) => host.Changed -= Render;
        host.Changed += Render;
        Render();
    }

    private static Visibility ShowIf(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    internal void SelectPeer(string id)
    {
        selected = id;
        Feedback("");
        Render();
    }

    private void Render()
    {
        rendering = true;
        Power.IsChecked = host.Enabled;
        try { Login.IsChecked = PeerLogin.Enabled; }
        catch (Exception ex) { Feedback(ex.Message, true); }
        Login.IsEnabled = host.Enabled || Login.IsChecked == true;
        RefreshPeers.IsEnabled = host.Enabled;
        var all = host.Devices.ToList();
        Computers.ItemsSource = all;
        // Do not select another device if the selected one leaves while the user is granting access.
        Computers.SelectedItem = all.FirstOrDefault(d => d.Id == selected);
        Empty.Visibility = ShowIf(all.Count == 0);
        Empty.Text = host.Enabled ? host.Failure ?? "正在搜索电脑…\n请确认对方已开启电脑互控，且专用网络允许 MiTVCast 通过防火墙。" : "电脑互控已关闭";
        rendering = false;
        RenderSelection();
    }

    private void Selected(object sender, SelectionChangedEventArgs e)
    {
        if (rendering) return;
        selected = Device?.Id;
        Feedback("");
        RenderSelection();
    }

    private void RenderSelection()
    {
        var d = Device;
        Intro.Visibility = ShowIf(d == null);
        SelectedPanel.Visibility = ShowIf(d != null);
        if (d == null) return;
        DeviceName.Text = d.Name;
        DeviceName.ToolTip = d.Name;
        DeviceId.Text = "ID " + d.ShortId;
        DeviceId.ToolTip = d.Id;
        DeviceInfo.Text = d.Platform + "  ·  " + (d.Address?.ToString() ?? "离线");
        var local = host.Granted(d.Id);
        ControlGrant.IsChecked = local != PeerAccess.None;
        UpdateGrant.IsChecked = local == PeerAccess.Update;
        ControlGrant.IsEnabled = true;
        UpdateGrant.IsEnabled = local != PeerAccess.None;
        Commands.IsEnabled = host.Enabled && d.Online && !waiting && d.RemoteAccess != PeerAccess.None;
        UpdateRemote.IsEnabled = d.RemoteAccess == PeerAccess.Update;
        RemoteState.Text = !host.Enabled ? "电脑互控已关闭" : !d.Online ? "对方离线" : d.RemoteAccess switch
        {
            PeerAccess.Update => "控制对方  ·  对方允许本机控制和更新",
            PeerAccess.Control => "控制对方  ·  对方允许本机控制，未允许安装更新",
            _ => "控制对方  ·  对方已关闭本机的控制权限"
        };
    }

    private void Feedback(string text, bool error = false)
    {
        Report.Text = text;
        Report.ToolTip = text;
        Report.Foreground = error ? Brushes.LightSalmon : (Brush)FindResource("Mint");
    }

    private void Change(Action edit)
    {
        try { edit(); }
        catch (Exception ex) { Feedback(ex.Message, true); }
        Render();
    }

    private void PowerClicked(object sender, RoutedEventArgs e) => Change(() =>
    {
        bool enabled = Power.IsChecked == true;
        if (enabled == host.Enabled || MessageBox.Show(this, enabled ?
            "同网电脑默认可控制投屏、访问共享视频和请求更新。保存的共享与授权会恢复，请只在信任的网络中开启。" :
            "这将断开远程桌面，暂停电脑和电视共享，并关闭登录启动。已保存的设备限制和网络授权会保留。",
            enabled ? "开启局域网互联？" : "关闭局域网互联？", MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.No) != MessageBoxResult.Yes || enabled == host.Enabled) return;
        if (!enabled) StopDesktop();
        if (!enabled && PeerLogin.Enabled) PeerLogin.Set(false);
        host.Enable(enabled);
        updateTray();
        Feedback(enabled ? "互控已开启。默认允许同一局域网中的设备控制和更新本机。" : "已关闭局域网发现、电脑互控和登录启动。设备限制保留。");
    });

    private void LoginClicked(object sender, RoutedEventArgs e) => Change(() =>
    {
        bool enabled = Login.IsChecked == true;
        PeerLogin.Set(enabled);
        Feedback(enabled ? "登录当前 Windows 账户后，MiTVCast 将在系统托盘运行。" : "已取消登录启动。");
    });

    private void RefreshClicked(object sender, RoutedEventArgs e) => host.Discover();

    private void DesktopClicked(object sender, RoutedEventArgs e) => ShowDesktop();

    internal void ShowDesktop()
    {
        if (OwnedWindows.OfType<DesktopWindow>().FirstOrDefault() is { } open)
        {
            open.Activate();
            return;
        }
        var window = new DesktopWindow(this);
        window.ShowDialog();
    }

    private void ControlClicked(object sender, RoutedEventArgs e)
    {
        if (Device is not PeerDevice d) return;
        bool allow = ControlGrant.IsChecked == true;
        Change(() =>
        {
            if (allow && MessageBox.Show(this,
                $"允许「{d.Name}」唤起本机窗口、控制投屏、访问共享视频和检查更新？\n\n请核对对方互控窗口上显示的设备 ID 为 {d.ShortId}。安装更新需单独授权。",
                "允许控制本机", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            if (!allow) StopDesktop();
            host.Grant(d, allow ? PeerAccess.Control : PeerAccess.None);
            Feedback(allow ? "已允许「" + d.Name + "」控制本机。对方刷新后即可使用。" : "已撤销「" + d.Name + "」的控制和更新权限。");
        });
    }

    private void PermissionClicked(object sender, RoutedEventArgs e)
    {
        if (Device is not PeerDevice d || host.Granted(d.Id) == PeerAccess.None) return;
        bool allow = UpdateGrant.IsChecked == true;
        Change(() =>
        {
            if (allow && MessageBox.Show(this, $"允许「{d.Name}」(ID {d.ShortId}) 发起本机 MiTVCast 更新？\n安装后应用会自动重启。投屏期间不会安装。",
                "允许更新本机", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            host.Grant(d, allow ? PeerAccess.Update : PeerAccess.Control);
            Feedback(allow ? "已允许「" + d.Name + "」更新本机 MiTVCast。" : "已撤销更新权限，保留控制权限。");
        });
    }

    private async void CommandClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string op || waiting || Device is not PeerDevice d) return;
        if (op == "update" && MessageBox.Show(this, $"让「{d.Name}」(ID {d.ShortId}) 检查并安装 MiTVCast 正式版更新？有新版时对方应用会重启。",
            "更新对方", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        waiting = true;
        RenderSelection();
        Feedback("正在等待 " + d.Name + " 回复…");
        try
        {
            var response = await host.RequestAsync(d, op);
            if (selected == d.Id) Feedback(d.Name + " · " + response);
        }
        catch (OperationCanceledException) { Feedback("请求已取消。"); }
        catch (Exception ex) { if (selected == d.Id) Feedback(ex.Message, true); }
        finally { waiting = false; RenderSelection(); }
    }
}
