using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace MiTVCast.Setup;

internal static class InstallOptions
{
    private static Form Dialog(string title, out FlowLayoutPanel layout)
    {
        var form = new Form
        {
            Text = title, StartPosition = FormStartPosition.CenterScreen,
            FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Font = SystemFonts.MessageBoxFont
        };
        layout = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Padding = new Padding(20, 16, 20, 14)
        };
        form.Controls.Add(layout);
        return form;
    }

    private static Label Explain(FlowLayoutPanel layout, string text)
    {
        var label = new Label
        {
            Text = text, AutoSize = true, MaximumSize = new Size(520, 0), UseMnemonic = false,
            Margin = new Padding(0, 0, 0, 12)
        };
        layout.Controls.Add(label);
        return label;
    }

    // A running installation may only keep the user's existing choices.
    internal static bool Ask(string title, string destination, Version? old, Version version, bool running,
        out DesktopNetwork? desktop)
    {
        using var form = Dialog(title, out var layout);
        Explain(layout, old == null ? "为当前用户安装 MiTVCast，完成后打开「电脑互控」。" :
            $"从 {old.ToString(3)} 升级到 {version.ToString(3)}，保留旧版、共享设置和登录启动选项。");
        Explain(layout, destination);
        bool saved = !running && DesktopNetwork.HasGrant;
        var network = running || saved ? null : DesktopNetwork.Candidate();
        if (running)
        {
            Explain(layout, "本次普通升级保留现有桌面授权。请先点「普通升级」，等安装包检查通过后，再按提示从托盘退出旧版。");
            Explain(layout, "退出旧版会断开当前远程桌面连接。安装程序将自动完成升级并打开新版，之后可以重新连接。");
        }
        else if (saved)
        {
            Explain(layout, "将保留原有桌面授权。要更改允许控制桌面的网络，请在「电脑互控 → 远程桌面」中核对。");
        }
        else
        {
            Explain(layout, "请只在可信的家庭网络使用。默认允许同网设备控制和更新本机 MiTVCast，可在「电脑互控」中关闭。");
            Explain(layout, network == null
                ? "远程桌面暂不可用。请确认只有一张物理网卡连接到可信的 Windows 专用网络，且只有一个有效的局域网 IPv4 地址。"
                : $"可选的桌面授权    「{network.Name}」 · {network.Local}    Windows 专用网络");
            Explain(layout, "允许后，在这个网络上，任何能连接的设备（包括访客）都能查看屏幕并使用键盘和鼠标，无需逐次确认。请只在自家可信网络授权。");
            Explain(layout, "每次连接都会显示共享提示。可在「电脑互控 → 远程桌面」中立即断开或撤销。普通安装不新增桌面授权，保留此前的选择。");
        }
        var buttons = new FlowLayoutPanel
        {
            AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Width = 520,
            MinimumSize = new Size(520, 0), WrapContents = false, Margin = new Padding(0)
        };
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Size = new Size(74, 34) };
        var install = new Button { Text = old == null ? "普通安装" : "普通升级", DialogResult = DialogResult.OK, Size = new Size(100, 34) };
        buttons.Controls.Add(cancel);
        if (!running && !saved) buttons.Controls.Add(new Button
        {
            Text = old == null ? "安装并允许此网络控制桌面" : "升级并允许此网络控制桌面",
            DialogResult = DialogResult.Yes, Enabled = network != null, Size = new Size(250, 34)
        });
        buttons.Controls.Add(install);
        layout.Controls.Add(buttons);
        form.CancelButton = cancel;
        form.AcceptButton = install;
        form.ActiveControl = install;
        var result = form.ShowDialog();
        desktop = result == DialogResult.Yes ? network : null;
        return result == DialogResult.OK || desktop != null;
    }

    internal static bool WaitForExit(string title, Process app)
    {
        using var form = Dialog(title, out var layout);
        Explain(layout, "安装包检查通过。请在 Windows 任务栏右下角的托盘中右键单击 MiTVCast，选择「完全退出」。");
        Explain(layout, "找不到图标时，请先展开隐藏的托盘图标。仅关闭主窗口不会退出程序。");
        Explain(layout, "退出旧版后，远程桌面会断开。请保留此窗口，安装程序会自动完成升级并打开新版，现有授权保持不变。");
        var remaining = Explain(layout, "等待旧版退出，180 秒后自动取消升级。");
        var cancel = new Button { Text = "取消升级", DialogResult = DialogResult.Cancel, Size = new Size(108, 34) };
        layout.Controls.Add(cancel);
        form.CancelButton = cancel;

        var clock = Stopwatch.StartNew();
        using var timer = new System.Windows.Forms.Timer { Interval = 250 };
        Exception? failure = null;
        timer.Tick += (_, _) =>
        {
            int seconds = 180 - (int)clock.Elapsed.TotalSeconds;
            if (seconds <= 0) { form.DialogResult = DialogResult.Cancel; return; }
            try
            {
                if (app.HasExited) { form.DialogResult = DialogResult.OK; return; }
                remaining.Text = $"等待旧版退出，{seconds} 秒后自动取消升级。";
            }
            catch (Exception ex)
            {
                failure = ex;
                form.DialogResult = DialogResult.Cancel;
            }
        };
        timer.Start();
        var result = form.ShowDialog();
        timer.Stop();
        if (failure != null) throw new System.IO.IOException("无法确认旧版已退出，升级已取消。", failure);
        return result == DialogResult.OK;
    }
}
