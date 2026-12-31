using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using System.Windows;
using System.Windows.Media;

namespace MiTVCast;

// Desktop enrollment is only exposed in this local dialog, never as a peer command.
internal partial class DesktopWindow : Window
{
    private bool installing;

    public DesktopWindow(PeerWindow owner)
    {
        Owner = owner;
        InitializeComponent();
        MaxHeight = Math.Min(MaxHeight, SystemParameters.WorkArea.Height);
        Resources[typeof(System.Windows.Controls.Button)] = owner.FindResource(typeof(System.Windows.Controls.Button));
        Activated += (_, _) => Refresh();
    }

    private static ServiceControllerStatus? Status()
    {
        using var service = new ServiceController(SunshinePackage.ServiceName);
        try { return service.Status; }
        catch (InvalidOperationException e) when (e.InnerException is Win32Exception { NativeErrorCode: 1060 })
        {
            return null; // ERROR_SERVICE_DOES_NOT_EXIST
        }
    }

    private void Refresh()
    {
        Install.IsEnabled = Settings.IsEnabled = Pair.IsEnabled = Clients.IsEnabled = false;
        try
        {
            var status = Status();
            ServiceState.Text = status switch
            {
                null => "Sunshine 未安装",
                ServiceControllerStatus.Running => "Sunshine 正在运行",
                ServiceControllerStatus.Stopped => "Sunshine 已停止",
                _ => "Sunshine 尚未就绪"
            };
            Install.Content = status == null ? "安装 Sunshine" : "已安装";
            Install.IsEnabled = !installing && status == null;
            Settings.IsEnabled = Pair.IsEnabled = Clients.IsEnabled = !installing && status == ServiceControllerStatus.Running;
        }
        catch (Exception)
        {
            ServiceState.Text = "无法读取服务状态";
            Feedback("请在「管理服务」中检查 Sunshine Service。", true);
        }
    }

    private void RefreshClicked(object sender, RoutedEventArgs e) => Refresh();

    private void Feedback(string message, bool error = false)
    {
        Report.Text = message;
        Report.Foreground = error ? Brushes.LightSalmon : (Brush)FindResource("Mint");
    }

    private async void InstallClicked(object sender, RoutedEventArgs e)
    {
        if (installing) return;
        try
        {
            if (Status() != null) { Refresh(); return; }
            string prompt = "安装 Sunshine " + SunshinePackage.Version + " 以共享这台 Windows 的桌面？\n\n" +
                "将校验本地安装包。如本机缺少安装包，将从 Sunshine 官方 GitHub 下载约 32 MB。" +
                "\n\n官方向导会请求管理员权限，添加防火墙规则并安装独立的后台服务。可在 Windows 设置中卸载 Sunshine。" +
                "\n\n请只在可信网络使用，保持路由器端口转发和 UPnP 关闭。安装后仍需手动配对。";
            if (MessageBox.Show(this, prompt, "安装桌面共享服务", MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes) return;
            installing = true;
            Refresh();
            Feedback("正在校验 Sunshine 安装包…");
            using var package = await PreparePackageAsync();
            if (!IsVisible || Status() != null) return;
            Feedback("请在 Windows 安装向导中完成操作。");
            using var process = SunshinePackage.StartInstaller(package);
            await Task.Run(() => process.WaitForExit());
            if (!IsVisible) return;
            switch (process.ExitCode)
            {
                case 0:
                    if (Status() == ServiceControllerStatus.Running) Feedback("请打开本机后台创建管理账户，然后配对 Mac。");
                    else Feedback("请在「管理服务」中检查 Sunshine Service，启动后点「刷新」。", true);
                    break;
                case 1602: Feedback("安装已取消。"); break;
                case 3010: Feedback("请重启 Windows 完成安装。"); break;
                default: Feedback("Sunshine 安装未完成，Windows 安装程序返回 " + process.ExitCode + "。", true); break;
            }
        }
        catch (Exception ex) { Feedback("安装未完成。" + ex.Message, true); }
        finally { installing = false; if (IsVisible) Refresh(); }
    }

    private async Task<FileStream> PreparePackageAsync()
    {
        try
        {
            var cached = await Task.Run(SunshinePackage.OpenVerified);
            if (cached != null) return cached;
        }
        catch (InvalidDataException)
        {
            if (!IsVisible || MessageBox.Show(this, "本地安装包校验失败。要从 Sunshine 官方 GitHub 重新下载并校验吗？",
                "重新获取 Sunshine", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                throw;
        }
        if (!IsVisible) throw new OperationCanceledException();
        Feedback("正在从 GitHub 下载 Sunshine，关闭窗口可取消本次安装。");
        byte[] bytes = await PeerUpdater.FetchAsync(SunshinePackage.Url, SunshinePackage.Size, true);
        if (!IsVisible) throw new OperationCanceledException();
        return await Task.Run(() =>
        {
            using var data = new MemoryStream(bytes, writable: false);
            SunshinePackage.Cache(data);
            return SunshinePackage.OpenVerified() ?? throw new IOException("找不到桌面组件。");
        });
    }

    private void WebClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Status() != ServiceControllerStatus.Running) { Refresh(); return; }
            const string local = "https://localhost:47990/";
            var url = sender == Pair ? local + "pin" : sender == Clients ? local + "clients" : local;
            using var browser = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            Feedback("本机管理地址 " + url);
        }
        catch (Exception) { Feedback("请在本机浏览器打开 https://localhost:47990/ 并确认 Sunshine 服务已启动。", true); }
    }

    private void ServicesClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            using var manager = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "services.msc"))
                { UseShellExecute = true });
            Feedback("在 Windows 服务中找到 Sunshine Service，按需启动或停止。");
        }
        catch (Exception) { Feedback("请从 Windows 开始菜单打开「服务」，查找 Sunshine Service。", true); }
    }
}
