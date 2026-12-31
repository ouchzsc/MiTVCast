using System.Drawing;
using System.Windows.Forms;

namespace MiTVCast.Setup;

internal static class InstallOptions
{
    // A single local opt-in applies to this installation only. Cancel closes without changes.
    internal static bool? Ask(string title, string destination, Version? old, Version version)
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
            Text = text, AutoSize = true, MaximumSize = new Size(460, 0), UseMnemonic = false,
            Margin = new Padding(0, 0, 0, 12)
        });
        Explain(old == null ? "为当前用户安装 MiTVCast，完成后打开「电脑互控」。" :
            $"从 {old.ToString(3)} 升级到 {version.ToString(3)}，保留旧版、共享设置和登录启动选项。");
        Explain(destination);
        Explain("请只在可信的家庭网络使用。默认允许同网设备控制和更新本机 MiTVCast，可在「电脑互控」中关闭。");
        var desktop = new CheckBox
        {
            Text = "同时安装并设置远程桌面（Sunshine）", Checked = false,
            AutoSize = true, Margin = new Padding(0, 3, 0, 6)
        };
        layout.Controls.Add(desktop);
        Explain("勾选后，Sunshine 官方向导会请求管理员权限、安装后台服务并配置防火墙。已有服务将直接进入配对设置。配对后的 Mac 可以查看完整桌面并使用键鼠。");
        Explain("不勾选只缓存组件，不会开启桌面共享。以后也可从「电脑互控 → 远程桌面」安装。");
        var buttons = new FlowLayoutPanel
        {
            AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Width = 460,
            MinimumSize = new Size(460, 0), WrapContents = false, Margin = new Padding(0)
        };
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Size = new Size(88, 32) };
        var install = new Button { Text = old == null ? "安装" : "升级", DialogResult = DialogResult.OK, Size = new Size(88, 32) };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(install);
        layout.Controls.Add(buttons);
        form.CancelButton = cancel;
        form.AcceptButton = install;
        return form.ShowDialog() == DialogResult.OK ? desktop.Checked : null;
    }
}
