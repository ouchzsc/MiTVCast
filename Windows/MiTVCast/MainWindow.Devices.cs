using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MiTVCast;

public partial class MainWindow
{
    private HomeDevice[] cards = Array.Empty<HomeDevice>();
    private PeerDevice[] computers = Array.Empty<PeerDevice>();
    private HomeDevice? detail;
    private string? focusKey;
    private bool requesting;

    private void RefreshDevices() => RenderDevices(peers?.Devices ?? Array.Empty<PeerDevice>(),
        peers?.Name ?? Environment.MachineName);

    internal void RenderDevices(IEnumerable<PeerDevice> found, string localName)
    {
        computers = found.Where(p => p.Online).ToArray();
        var next = HomeDevice.Build(computers, devices, localName);
        // Periodic discovery usually returns identical rows. Keep the current keyboard focus and scroll position.
        if (!cards.Select(d => (d.Key, d.Name, d.Caption)).SequenceEqual(next.Select(d => (d.Key, d.Name, d.Caption))))
        {
            var focused = (Keyboard.FocusedElement as Button)?.DataContext as HomeDevice;
            cards = next;
            DeviceList.ItemsSource = cards;
            if (focused != null && HomePage.IsVisible) FocusDevice(focused.Key);
        }
        RenderDetail();
    }

    private void FocusDevice(string key)
    {
        if (!IsActive) return;
        DeviceList.UpdateLayout();
        var card = cards.FirstOrDefault(d => d.Key == key);
        if (card != null && DeviceList.ItemContainerGenerator.ContainerFromItem(card) is ContentPresenter item
            && VisualTreeHelper.GetChildrenCount(item) > 0 && VisualTreeHelper.GetChild(item, 0) is Button button)
        {
            button.Focus();
            button.BringIntoView();
        }
        else HomeRefresh.Focus();
    }

    private void ShowPage(Grid page)
    {
        if (page.Visibility == Visibility.Visible) return;
        AddressPopup.IsOpen = SharePopup.IsOpen = false;
        if (page != CastPage && dragging)
        {
            // Esc can hide the timeline before its mouse-up event. Cancel the preview without seeking.
            dragging = false;
            Render();
        }
        HomePage.Visibility = Show(page == HomePage);
        DetailPage.Visibility = Show(page == DetailPage);
        CastPage.Visibility = Show(page == CastPage);
        if (page != DetailPage) detail = null;
    }

    private void GoHome(object sender, RoutedEventArgs e)
    {
        ShowPage(HomePage);
        if (focusKey != null) FocusDevice(focusKey);
        else if (IsActive) HomeRefresh.Focus();
    }

    private void RenderHomeState()
    {
        HomeRefresh.IsEnabled = !searching;
        HomeRefresh.ToolTip = searching ? "正在查找设备…" : "重新查找设备  Ctrl+R";
        ResumeCast.Visibility = Show(playback != null || movie != null);
        ResumeCast.Content = playback != null ? "返回播放" : "返回投屏";
        HomeSharing.Visibility = Show(Sharing.Root != null);
        HomeSharing.ToolTip = ShareButton.ToolTip;
        LocalCast.Content = playback != null ? "返回播放" : "投屏到电视";
        LocalShare.Content = Sharing.Root != null ? "管理共享" : "共享目录";
        ManualTV.IsEnabled = playback == null;
    }

    private void RefreshHome(object sender, RoutedEventArgs e)
    {
        peers?.Discover();
        Refresh(sender, e);
    }

    private void FindDevices(object sender, RoutedEventArgs e)
    {
        focusKey = null;
        ShowPage(DetailPage);
        detail = null;
        RenderDetail();
        if (IsActive) DetailBack.Focus();
    }

    private void RetryDiscovery(object sender, RoutedEventArgs e)
    {
        GoHome(sender, e);
        RefreshHome(sender, e);
    }

    private void DeviceClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: HomeDevice card } || !cards.Contains(card)) return;
        focusKey = card.Key;
        if (card.Kind == HomeDeviceKind.TV)
        {
            if (playback != null && Target?.IP != card.Id)
            {
                Message("请先返回播放，停止当前投屏后再切换电视。");
                return;
            }
            if (playback == null)
            {
                var row = TVs.Items.OfType<Renderer>().FirstOrDefault(d => d.IP == card.Id);
                if (row == null) return;
                TVs.SelectedItem = row;
                Message(null);
            }
            OpenCast(sender, e);
            return;
        }

        detail = card;
        PeerFeedback.Text = "";
        ShowPage(DetailPage);
        RenderDetail();
        if (IsActive) DetailBack.Focus();
    }

    private PeerDevice? SelectedComputer => detail?.Kind == HomeDeviceKind.Peer ?
        computers.FirstOrDefault(d => d.Id == detail.Id && d.Online) : null;

    private void RenderDetail()
    {
        if (DetailPage.Visibility != Visibility.Visible) return;
        LocalActions.Visibility = Show(detail?.Kind == HomeDeviceKind.Local);
        PeerActions.Visibility = Show(detail?.Kind == HomeDeviceKind.Peer);
        FindActions.Visibility = Show(detail == null);
        DetailArt.Visibility = Show(detail != null);
        if (detail == null)
        {
            DetailTitle.Text = "找不到设备？";
            DetailCaption.Text = "连接帮助";
            return;
        }

        // A peer can disappear and another computer with the same name can join.
        // Keep the original identity until the user explicitly selects a different device.
        var card = cards.FirstOrDefault(d => d.Key == detail.Key) ?? detail;
        DetailTitle.Text = card.Name;
        if ((DetailArt.Source as BitmapImage)?.UriSource.AbsoluteUri != card.Art)
            DetailArt.Source = new BitmapImage(new Uri(card.Art));
        DetailCaption.Text = card.Caption;
        if (card.Kind != HomeDeviceKind.Peer) return;
        var peer = SelectedComputer;
        QuickActions.IsEnabled = !requesting && peer != null && peer.RemoteAccess != PeerAccess.None;
        MoreActions.IsEnabled = !requesting && peer != null;
        if (peer == null || peer.RemoteAccess == PeerAccess.None)
        {
            DetailCaption.Text += peer == null ? " · 已离线" : " · 对方未允许控制";
            PeerFeedback.Text = "";
        }
    }

    private void OpenCast(object sender, RoutedEventArgs e)
    {
        ShowPage(CastPage);
        if (TVs.SelectedItem != null) TVs.ScrollIntoView(TVs.SelectedItem);
        if (IsActive) CastBack.Focus();
    }

    private void OpenAddress(object sender, RoutedEventArgs e)
    {
        if (playback != null) return;
        ShowPage(CastPage);
        CastPage.UpdateLayout();
        ShowAddress(sender, e);
        AddressBox.Clear();
    }

    private void OpenSharing(object sender, RoutedEventArgs e)
    {
        ShowPage(CastPage);
        CastPage.UpdateLayout();
        ShowShare(sender, e);
    }

    private void FocusSharing(object sender, EventArgs e)
    {
        if (IsActive) SharingTitle.Focus();
    }

    private void SharingKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        SharePopup.IsOpen = false;
        if (IsActive) ShareButton.Focus();
    }

    private void OpenDesktopSettings(object sender, RoutedEventArgs e)
    {
        ShowPeers(sender, e);
        peerWindow?.ShowDesktop();
    }

    private void ShowSelectedPeer(object sender, RoutedEventArgs e)
    {
        if (SelectedComputer is not PeerDevice peer || requesting) return;
        ShowPeers(sender, e);
        peerWindow?.SelectPeer(peer.Id);
    }

    private async void PeerCommand(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string command } || command is not ("status" or "show") ||
            peers == null || requesting || SelectedComputer is not PeerDevice peer || peer.RemoteAccess == PeerAccess.None) return;
        var selected = detail;
        requesting = true;
        RenderDetail();
        PeerFeedback.Text = "正在等待回复…";
        string result;
        try { result = await peers.RequestAsync(peer, command); }
        catch (OperationCanceledException) { result = "请求已取消。"; }
        catch (Exception ex) { result = ex.Message; }
        requesting = false;
        if (lifetime.IsCancellationRequested) return;
        if (detail == selected && SelectedComputer == peer) PeerFeedback.Text = result;
        RenderDetail();
    }
}
