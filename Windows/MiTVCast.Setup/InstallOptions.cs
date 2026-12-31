using System.Drawing;
using System.Windows.Forms;

namespace MiTVCast.Setup;

internal static class InstallOptions
{
    // A single local opt-in applies to this installation only. Cancel closes without changes.
    internal static bool Ask(string title, string destination, Version? old, Version version, out DesktopNetwork? desktop)
    {
        using var form = new Form
        {
            Text = title, StartPosition = FormStartPosition.CenterScreen,
            FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Font = SystemFonts.MessageBoxFont
        };
        var layout = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Padding = new Padding(20, 16, 20, 14)
        };
        form.Controls.Add(layout);
        void Explain(string text) => layout.Controls.Add(new Label
        {
            Text = text, AutoSize = true, MaximumSize = new Size(520, 0), UseMnemonic = false,
            Margin = new Padding(0, 0, 0, 12)
        });
        Explain(old == null ? "为当前用户安装 MiTVCast，完成后打开「电脑互控」。" :
            $"从 {old.ToString(3)} 升级到 {version.ToString(3)}，保留旧版、共享设置和登录启动选项。");
        Explain(destination);
        Explain("请只在可信的家庭网络使用。默认允许同网设备控制和更新本机 MiTVCast，可在「电脑互控」中关闭。");
        var network = DesktopNetwork.Candidate();
        Explain(network == null
            ? "远程桌面暂不可用。请确认只有一张物理网卡连接到可信的 Windows 专用网络，且只有一个有效的局域网 IPv4 地址。"
            : $"可选的桌面授权    「{network.Name}」 · {network.Local}    Windows 专用网络");
        Explain("允许后，在这个网络上，任何能连接的设备（包括访客）都能查看屏幕并使用键盘和鼠标，无需逐次确认。请只在自家可信网络授权。");
        Explain("每次连接都会显示共享提示。可在「电脑互控 → 远程桌面」中立即断开或撤销。普通安装不新增桌面授权，保留此前的选择。");
        var buttons = new FlowLayoutPanel
        {
            AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Width = 520,
            MinimumSize = new Size(520, 0), WrapContents = false, Margin = new Padding(0)
        };
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Size = new Size(74, 34) };
        var install = new Button { Text = old == null ? "普通安装" : "普通升级", DialogResult = DialogResult.OK, Size = new Size(100, 34) };
        var allow = new Button
        {
            Text = old == null ? "安装并允许此网络控制桌面" : "升级并允许此网络控制桌面",
            DialogResult = DialogResult.Yes, Enabled = network != null, Size = new Size(250, 34)
        };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(allow);
        buttons.Controls.Add(install);
        layout.Controls.Add(buttons);
        form.CancelButton = cancel;
        form.AcceptButton = install;
        form.ActiveControl = install;
        var result = form.ShowDialog();
        desktop = result == DialogResult.Yes ? network : null;
        return result == DialogResult.OK || desktop != null;
    }
}
