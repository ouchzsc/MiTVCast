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
        ShareButton.ToolTip = active ? "管理共享目录 · " + Sharing.Status : "让电视用遥控器浏览本机视频";
        ShareLight.Visibility = SharePath.Visibility = ShareStatus.Visibility = EndSharing.Visibility = Show(active);
        ShareLight.Fill = Sharing.Online ? (Brush)FindResource("Mint") : Brushes.Orange;
        SharePath.Text = Sharing.Root;
        ShareStatus.Text = Sharing.Status + "  ·  " + Sharing.Address;
        EndSharing.IsEnabled = !busy;
        PickFolder.IsEnabled = target != null && playback == null && inspecting == null;
        PickFolder.Content = active ? "重新选择…" : "选择目录…";
        ShareHint.Text = playback != null ? "投屏结束后可更换目录。停止共享也会结束从目录发起的播放。" :
            target == null ? "请在电视上打开 MiTVCast 并选中这台电视。也可以点「＋」输入接收地址。电视自带的 DLNA 仅支持单文件投屏。" :
            $"允许 {target.IP} 用遥控器浏览并播放所选目录及子目录中的视频。连接成功后，下次打开应用会自动恢复共享。";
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
        if (target == null || playback != null) return;
        SharePopup.IsOpen = false;
        using var picker = new Forms.FolderBrowserDialog
        {
            Description = $"选择允许 {target.IP} 浏览和播放的视频目录",
            ShowNewFolderButton = false,
            SelectedPath = Sharing.Root ?? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)
        };
        if (picker.ShowDialog(new DialogOwner(this)) != Forms.DialogResult.OK) return;
        if (MessageBox.Show(this, $"将以下目录及子目录中的视频共享给 {target.IP}？\r\n\r\n{picker.SelectedPath}\r\n\r\n" +
            "连接成功后将自动恢复共享。请仅在可信的局域网内使用。", "共享此目录",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (playback != null || lifetime.IsCancellationRequested) return;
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
        if (libraryMovie != null)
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
