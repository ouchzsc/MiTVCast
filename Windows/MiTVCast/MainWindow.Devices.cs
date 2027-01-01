using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MiTVCast;

public partial class MainWindow
{
    private HomeDevice[] cards = Array.Empty<HomeDevice>();
    private PeerDevice[] computers = Array.Empty<PeerDevice>();
    private string? focusKey;

    private void RefreshDevices() => RenderDevices(peers?.Devices ?? Array.Empty<PeerDevice>(),
        peers?.Name ?? localDeviceName);

    internal void RenderDevices(IEnumerable<PeerDevice> found, string localName)
    {
        computers = found.Where(p => p.Online).ToArray();
        var next = HomeDevice.Build(computers, localName);
        // Periodic discovery usually returns identical rows. Keep the current keyboard focus and scroll position.
        bool changed = !cards.Select(d => (d.Key, d.Name, d.Caption)).SequenceEqual(next.Select(d => (d.Key, d.Name, d.Caption)));
        if (changed)
        {
            var focused = (Keyboard.FocusedElement as Button)?.DataContext as HomeDevice;
            cards = next;
            DeviceList.ItemsSource = cards.Concat(new[] { HomeDevice.Live, HomeDevice.Vod }).ToArray();
            if (focused != null && HomePage.IsVisible) FocusDevice(focused.Key);
        }
        RenderHomeState();
        RefreshShelfIdentity();
    }

    private void FocusDevice(string key)
    {
        if (!IsActive) return;
        DeviceList.UpdateLayout();
        var card = DeviceList.Items.OfType<HomeDevice>().FirstOrDefault(d => d.Key == key);
        if (card != null && DeviceList.ItemContainerGenerator.ContainerFromItem(card) is ContentPresenter item
            && VisualTreeHelper.GetChildrenCount(item) > 0 && VisualTreeHelper.GetChild(item, 0) is Button button)
        {
            button.Focus();
            button.BringIntoView();
        }
        else HomeRefresh.Focus();
    }

    private bool OverlayVisible => LocalSettings.Visibility == Visibility.Visible || DialogShade.Visibility == Visibility.Visible;

    private void ShowPage(FrameworkElement page)
    {
        Intro.Finish();
        LocalSettings.Visibility = Visibility.Collapsed;
        CloseDialog();
        if (page.Visibility == Visibility.Visible) return;
        AddressPopup.IsOpen = SharePopup.IsOpen = false;
        if (page != CastPage && dragging)
        {
            dragging = false;
            Render();
        }
        if (page != Shelf) InvalidateShelf();
        if (page != Channels && Channels.Visibility == Visibility.Visible) Channels.Leave();
        Channels.Visibility = Show(page == Channels);
        HomePage.Visibility = Show(page == HomePage);
        Shelf.Visibility = Show(page == Shelf);
        Viewer.Visibility = Show(page == Viewer);
        CastPage.Visibility = Show(page == CastPage);
    }

    private void GoHome(object sender, RoutedEventArgs e)
    {
        ShowPage(HomePage);
        RenderHomeState();
        if (focusKey != null) FocusDevice(focusKey);
        else if (IsActive) HomeRefresh.Focus();
    }

    private void RenderHomeState()
    {
        HomeRefresh.IsEnabled = !searching;
        HomeRefresh.ToolTip = searching ? "正在查找设备…" : "重新查找设备  Ctrl+R";
        // A stopped library cast can leave its preview in the classic player.
        // Only an explicitly selected local file is a resumable draft.
        ResumeCast.Visibility = Show(screening != null || playback != null || (movie != null && libraryMovie == null));
        ResumeCast.Content = playback != null || screening != null ? "返回播放" : "返回投屏";
        HomeSharing.Visibility = Show(Sharing.Root != null || desktopLibrary?.Root != null);
        HomeSharing.ToolTip = "管理共享视频和本机授权";
        bool off = peers?.Enabled == false;
        bool single = off || cards.Length == 1;
        FindButton.Visibility = Show(!single);
        bool finding = firstSearch && cards.Length == 1;
        FirstSearch.Visibility = Show(finding);
        SingleDevice.Visibility = Show(single && !finding);
        SingleTitle.Text = off ? "已关闭局域网互联" : "未发现其他电脑";
        SingleRetry.Content = off ? "开启互联" : searching ? "正在搜索…" : "重新搜索";
        SingleRetry.IsEnabled = off || !searching;
        RefreshLocalSettings();
    }

    private void RefreshHome(object sender, RoutedEventArgs e)
    {
        peers?.Discover();
        Refresh(sender, e);
    }

    private void FindDevices(object sender, RoutedEventArgs e) => ShowHelpOverlay();

    private void DevicePreferences(object sender, RoutedEventArgs e) => OpenLocalSettings();

    private void SingleClicked(object sender, RoutedEventArgs e)
    {
        if (peers?.Enabled == false)
        {
            OpenLocalSettings();
            ConfirmLinkChange();
        }
        else RefreshHome(sender, e);
    }

    private void DeviceClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: HomeDevice card } || !DeviceList.Items.Contains(card)) return;
        focusKey = card.Key;
        Message(null);
        if (card.Kind is HomeDeviceKind.Live or HomeDeviceKind.Vod)
        {
            ShowPage(Channels);
            Channels.Open(card.Kind == HomeDeviceKind.Live);
            return;
        }
        Browse(card);
    }

    private void OpenCast(object sender, RoutedEventArgs e)
    {
        if (sender == ResumeCast && screening != null)
        {
            ShowPage(Viewer);
            return;
        }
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

}
