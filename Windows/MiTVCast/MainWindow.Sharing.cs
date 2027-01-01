using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace MiTVCast;

public partial class MainWindow
{
    private Renderer? ShareTarget => Target?.IsReceiver == true ? Target :
        devices.FirstOrDefault(r => r.IsReceiver && r.IP == Target?.IP);

    private void ShowAddress(object sender, RoutedEventArgs e)
    {
        AddressError.Visibility = Visibility.Collapsed;
        AddressBox.Text = Target?.IP ?? "";
        AddressPopup.IsOpen = true;
    }

    private void FocusAddress(object sender, EventArgs e)
    {
        AddressBox.Focus();
        AddressBox.SelectAll();
    }

    private void AddressKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) AddressPopup.IsOpen = false;
        if (e.Key == Key.Return) { e.Handled = true; AddTV(sender, e); }
    }

    private void CancelAddress(object sender, RoutedEventArgs e) => AddressPopup.IsOpen = false;

    private void AddTV(object sender, RoutedEventArgs e)
    {
        if (playback != null) return;
        try
        {
            var manual = ReceiverBrowser.Manual(AddressBox.Text);
            manualAddress = AddressBox.Text.Trim();
            preferred = manual;
            pinnedService = true;
            UpdateDevices();
            AddressPopup.IsOpen = false;
            Message(null);
            Render();
        }
        catch (IOException error)
        {
            AddressError.Text = error.Message;
            AddressError.Visibility = Visibility.Visible;
        }
    }

    private void RenderSharing()
    {
        var target = ShareTarget;
        bool active = Sharing.Root != null;
        var name = active ? Path.GetFileName(Sharing.Root) : null;
        ShareName.Text = active ? (string.IsNullOrEmpty(name) ? "电脑视频" : name) : "共享目录";
        ShareButton.Foreground = (Brush)FindResource(active ? "Mint" : "Muted");
        ShareButton.ToolTip = active ? "管理共享目录 · " + Sharing.Status : "用电视遥控器浏览本机视频和种子文件";
        ShareLight.Visibility = SharePath.Visibility = ShareStatus.Visibility = EndSharing.Visibility = Show(active);
        ShareLight.Fill = Sharing.Online ? (Brush)FindResource("Mint") : Brushes.Orange;
        SharePath.Text = Sharing.Root;
        ShareStatus.Text = Sharing.Status + "  ·  " + Sharing.Address;
        EndSharing.IsEnabled = !busy;
        PickFolder.IsEnabled = peers?.Enabled != false && target != null && playback == null && inspecting == null;
        PickFolder.Content = active ? "重新选择…" : "选择目录…";
        ShareHint.Text = peers?.Enabled == false ? "请先在本机设置中开启局域网互联。" : playback != null ? "投屏结束后可更换目录。停止电视共享也会中断从该共享发起的播放。" :
            target == null ? "请在电视上打开 MiTVCast 并选中这台电视。也可以点「＋」输入接收地址。电视自带的 DLNA 仅支持单文件投屏。" :
            $"允许 {target.IP} 浏览视频和 .torrent 文件，并按需显示同名封面或视频缩略图。下次启动时自动恢复共享。";
    }

    private void ShowShare(object sender, RoutedEventArgs e)
    {
        RenderSharing();
        SharePopup.IsOpen = true;
    }

    private sealed class DialogOwner : Forms.IWin32Window
    {
        public IntPtr Handle { get; }
        public DialogOwner(Window owner) => Handle = new WindowInteropHelper(owner).Handle;
    }

    private void ChooseFolder(object sender, RoutedEventArgs e)
    {
        var target = ShareTarget;
        if (peers?.Enabled == false || target == null || playback != null) return;
        SharePopup.IsOpen = false;
        using var picker = new Forms.FolderBrowserDialog
        {
            Description = $"选择允许 {target.IP} 浏览和播放的视频目录",
            ShowNewFolderButton = false,
            SelectedPath = Sharing.Root ?? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)
        };
        if (picker.ShowDialog(new DialogOwner(this)) != Forms.DialogResult.OK) return;
        if (MessageBox.Show(this, $"将以下目录及子目录中的视频和 .torrent 文件共享给 {target.IP}？\r\n\r\n{picker.SelectedPath}\r\n\r\n" +
            "电视浏览时可按需获取视频画面和同文件夹下与视频或种子同名的 JPG、JPEG、PNG 封面缩略图。\r\n" +
            "种子可能包含私人链接。打开种子时，文件会发送给电视，由电视下载和缓存视频。\r\n" +
            "连接成功后，下次启动将自动恢复共享。请仅在可信的局域网内使用。", "共享此目录",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (peers?.Enabled == false || playback != null || lifetime.IsCancellationRequested) return;
        try
        {
            Sharing.Start(picker.SelectedPath, target);
            Message(null);
        }
        catch (Exception ex) { Message("无法共享此目录。" + ex.Message); }
    }

    private async void StopSharing(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        SharePopup.IsOpen = false;
        string? error = null;
        try { Sharing.Stop(); }
        catch (Exception ex) { error = "无法删除已保存的共享设置。" + ex.Message; }
        if (libraryMovie != null && libraryMovie != desktopSelection)
        {
            if (playback != null) await ControlAsync(p => p.StopAsync(), true);
            Clear(this, e);
        }
        if (error != null) Message(error);
        Render();
    }

    private async Task PlayFromLibraryAsync(LibraryVideo video, Renderer tv, CancellationToken token)
    {
        // The remote can return to the list and select another title between status polls.
        if (!busy && playback?.ReceiverStopped == true) Finish(null);
        if (busy || playback != null || inspecting != null) throw new PlaybackBusyException();
        using var pin = video.Pin();
        pinnedService = false;
        UpdateDevices(tv);
        await LoadAsync(video.Path, video);
        token.ThrowIfCancellationRequested();
        if (libraryMovie != video || movie != video.Path || playback != null || busy || Target?.Control != tv.Control)
            throw new PlaybackBusyException();
        await BeginAsync(tv);
        if (playback == null) throw new IOException("投屏未启动。");
    }
}
