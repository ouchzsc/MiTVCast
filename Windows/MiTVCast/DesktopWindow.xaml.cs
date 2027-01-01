using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MiTVCast;

// Grant only through a local, explicit click on the displayed network.
internal partial class DesktopWindow : Window
{
    private readonly PeerWindow peers;
    private DesktopNetwork? displayed;

    public DesktopWindow(PeerWindow owner)
    {
        Owner = peers = owner;
        InitializeComponent();
        MaxHeight = Math.Min(MaxHeight, SystemParameters.WorkArea.Height);
        Resources[typeof(Button)] = owner.FindResource(typeof(Button));
        Activated += (_, _) => Refresh();
    }

    private void Refresh()
    {
        Allow.IsEnabled = false;
        Revoke.IsEnabled = true;
        displayed = null;
        try
        {
            var (state, candidate) = DesktopNetwork.Inspect(forSelection: true);
            displayed = candidate;
            Revoke.IsEnabled = state != DesktopNetwork.Access.NotSaved;
            bool available = MediaTools.Available;
            State.Text = DesktopNetwork.Describe(state) + (!peers.ControlEnabled ? " · 电脑互控已关闭" :
                !available ? " · 请使用含 FFmpeg 的完整版" : "");
            if (state == DesktopNetwork.Access.Unreadable)
            {
                Network.Text = "无法读取或解密授权。请确认使用原 Windows 账户并检查设置权限。确认不再需要原授权后，可先撤销再重新选择。";
                return;
            }
            Network.Text = displayed == null
                ? "未找到唯一可用的专用网络。请使用普通用户权限，连接单一的家庭 Wi-Fi 或有线网络后刷新。"
                : $"「{displayed.Name}」 · {displayed.Local}  ·  Windows 专用网络";
            if (state == DesktopNetwork.Access.Mismatch)
                Network.Text += "\n重新连接原网络和网卡即可沿用授权。允许当前网络会替换原授权。";
            if (state == DesktopNetwork.Access.Authorized && DesktopShare.LastRequestOffNetwork)
                Network.Text += "\n上次请求来自其他网段。请让 Mac 连接本机所在的家庭网络。";
            Allow.IsEnabled = peers.ControlEnabled && available && displayed != null && state != DesktopNetwork.Access.Authorized;
        }
        catch (Exception)
        {
            State.Text = "无法读取桌面授权";
            Network.Text = "请检查当前 Windows 账户的设置权限，然后刷新网络。";
        }
    }

    private void Feedback(string text, bool error = false)
    {
        Report.Text = text;
        Report.Foreground = error ? Brushes.LightSalmon : (Brush)FindResource("Mint");
    }

    private void RefreshClicked(object sender, RoutedEventArgs e)
    {
        Feedback("");
        Refresh();
    }

    private void AllowClicked(object sender, RoutedEventArgs e)
    {
        var selected = displayed;
        if (selected == null || !Allow.IsEnabled || !peers.ControlEnabled || !MediaTools.Available) return;
        try
        {
            peers.StopDesktop();
            selected.Allow();
            Feedback("已保存选择。可在 Mac 的「电脑互控」中连接本机。");
        }
        catch (Exception ex) { Feedback("无法授予桌面访问权限。" + ex.Message, true); }
        Refresh();
    }

    private void DisconnectClicked(object sender, RoutedEventArgs e)
    {
        peers.StopDesktop();
        Feedback("已停止本次共享。保留网络授权，可再次连接。");
    }

    private void RevokeClicked(object sender, RoutedEventArgs e)
    {
        peers.StopDesktop();
        try
        {
            DesktopNetwork.Disable();
            Feedback("已断开并撤销桌面授权。");
        }
        catch (Exception ex) { Feedback("本次已断开，无法清除保存的授权。" + ex.Message, true); }
        Refresh();
    }
}
