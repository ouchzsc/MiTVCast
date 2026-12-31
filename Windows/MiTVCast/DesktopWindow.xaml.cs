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
            var active = DesktopNetwork.Current();
            bool saved = DesktopNetwork.HasGrant;
            displayed = active ?? DesktopNetwork.Candidate();
            Revoke.IsEnabled = saved;
            bool ready = peers.ControlEnabled && MediaTools.Available;
            State.Text = !peers.ControlEnabled ? "电脑互控已关闭，桌面不可连接" :
                !MediaTools.Available ? "请使用含 FFmpeg 的完整版" :
                active != null ? "已允许此专用网络控制桌面" :
                saved ? "已保存的授权在当前网络不生效" : "尚未授权桌面共享";
            Network.Text = displayed == null
                ? "未找到唯一可用的专用网络。请使用普通用户权限，连接单一的家庭 Wi-Fi 或有线网络后刷新。"
                : $"「{displayed.Name}」 · {displayed.Local}  ·  Windows 专用网络";
            Allow.IsEnabled = ready && displayed != null && active == null;
        }
        catch (Exception ex)
        {
            State.Text = "无法读取桌面授权";
            Network.Text = ex.Message;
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
