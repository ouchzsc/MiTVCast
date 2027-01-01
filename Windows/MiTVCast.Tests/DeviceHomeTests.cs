using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MiTVCast.Tests;

internal static class DeviceHomeTests
{
    internal static void Run(string folder, Action<bool, string> check)
    {
        const string local = "Mira's Studio";
        var mac = Computer(1, "随身 MacBook");
        var tv = Television(2, "客厅电视");
        var found = Array.Empty<Renderer>();
        var window = new MainWindow(_ => Task.FromResult(found),
            Path.Combine(folder, $"home-{Guid.NewGuid():N}.json"), deviceName: local)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
            ShowInTaskbar = false, ShowActivated = false
        };

        // Settle Loaded, data bindings and generated card templates on this STA.
        void Layout() => window.Dispatcher.Invoke(window.UpdateLayout, DispatcherPriority.Background);
        void Click(Button button)
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout();
        }
        Button[] Cards() => Descendants<Button>(window.DeviceList)
            .Where(button => button.DataContext is HomeDevice).ToArray();
        bool AtHome() => window.HomePage.IsVisible && !window.Shelf.IsVisible && !window.LocalSettings.IsVisible &&
            !window.Viewer.IsVisible && !window.CastPage.IsVisible && !window.DialogShade.IsVisible;
        var shelf = window.Shelf;
        var settings = window.LocalSettings;
        try
        {
            window.Show();
            Layout();
            var visual = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
            window.Width += 936 - visual.ActualWidth;
            window.Height += 594 - visual.ActualHeight;
            Layout();
            check(AtHome() && window.SingleDevice.IsVisible && window.DeviceScroll.IsVisible &&
                !window.FindButton.IsVisible && window.SingleTitle.Text == "未发现其他电脑" &&
                window.SingleRetry.IsEnabled && window.DeviceList.Items.OfType<HomeDevice>()
                    .Select(d => d.Key).SequenceEqual(new[] { "local", "live", "vod" }) &&
                window.DeviceList.Items.OfType<HomeDevice>().First() is { Kind: HomeDeviceKind.Local, Name: local },
                "WPF keeps local and online choices available when discovery finds no other device");
            check(window.HomeMark.IsVisible && LoadedImage(window.HomeMark), "WPF loads the embedded home mark");
            Click(Cards()[0]);
            check(shelf.IsVisible && shelf.SectionTitle.Text == "本机片库" && shelf.DeviceName.Text == local &&
                !settings.IsVisible && Equals(shelf.NoticeButton.Content, "选择本机文件夹"),
                "the only computer opens its library without requiring another device or sharing");
            Click(shelf.BackButton);
            check(AtHome() && Cards()[0].IsVisible, "Back from the local shelf restores the local card");
            Click(Descendants<Button>(window.HomePage).Single(b => AutomationProperties.GetName(b) == "本机设置"));
            check(settings.IsVisible && settings.Page.IsVisible && !settings.Shade.IsVisible && !window.PageStack.IsEnabled &&
                settings.Folders.IsVisible && settings.Desktop.IsVisible && settings.Lan.IsVisible,
                "home gear opens local sharing, desktop and LAN settings over the disabled home page");
            Click(settings.Folders);
            check(settings.Shade.IsVisible && settings.Options.Children.OfType<Button>()
                .Any(b => b.IsVisible && b.IsEnabled && Equals(b.Content, "设置电视共享")),
                "folder settings retain TV sharing without a home TV card");
            Click(settings.ClosePopup);
            Click(settings.ReturnHome);
            check(AtHome() && window.PageStack.IsEnabled, "settings return restores the device page");
            Click(Descendants<Button>(window.SingleDevice).Single(b => Equals(b.Content, "查看帮助")));
            check(window.DialogShade.IsVisible && window.DialogTitle.Text == "找不到设备？" && !window.PageStack.IsEnabled &&
                window.DialogCopy.Text.Contains("在这台电脑上播放") &&
                window.DialogOptions.Children.OfType<Button>().Any(b => b.IsEnabled && AutomationProperties.GetName(b) == "输入电视地址"),
                "single-device help offers manual TV entry and prevents actions behind the overlay");
            Click(window.Dismiss);
            check(AtHome() && window.SingleDevice.IsVisible && window.PageStack.IsEnabled, "dismissing help keeps the single-device page");

            var initial = Cards();
            found = new[] { tv };
            Click(window.SingleRetry);
            check(window.TVs.Items.Count == 1 && window.TVs.Items[0] is Renderer receiver && receiver.IP == tv.IP &&
                window.SingleDevice.IsVisible && window.SingleTitle.Text == "未发现其他电脑" &&
                Cards().SequenceEqual(initial) && Cards().Length == 3,
                "TV discovery preserves local, live and VOD cards and reports only the absence of peer computers");
            window.RenderDevices(new[] { mac }, local);
            Layout();
            var cards = Cards();
            var devices = cards.Select(card => (HomeDevice)card.DataContext).ToArray();
            check(!window.SingleDevice.IsVisible && window.DeviceScroll.IsVisible && window.FindButton.IsVisible &&
                devices.Select(d => d.Kind).SequenceEqual(new[] { HomeDeviceKind.Peer, HomeDeviceKind.Local,
                    HomeDeviceKind.Live, HomeDeviceKind.Vod }) &&
                devices[0].Id == mac.Id && devices[1].Name == local,
                "WPF shows only computers, live TV and online video while a TV is online");
            check(cards.All(b => b.ActualWidth == cards[0].ActualWidth && b.ActualHeight == cards[0].ActualHeight &&
                b.TranslatePoint(new Point(), window).Y == cards[0].TranslatePoint(new Point(), window).Y),
                "all four equal cards fit on a single row");
            check(cards.All(card => card.IsVisible && Descendants<Image>(card).Any(LoadedImage)) &&
                cards.All(card => Descendants<TextBlock>(card).Any(t => t.Text == ((HomeDevice)card.DataContext).DisplayName)),
                "WPF renders device artwork and binds the name on every card");
            Capture(visual, Path.Combine(folder, "device-home.jpg"));

            Click(window.FindButton);
            check(window.DialogShade.IsVisible && window.DialogAccept.IsVisible, "multi-device help offers a new search");
            Click(window.Dismiss);
            Click(cards[0]);
            check(shelf.IsVisible && !window.HomePage.IsVisible && !window.CastPage.IsVisible && !window.Viewer.IsVisible &&
                shelf.DeviceName.Text == mac.Name && shelf.SectionTitle.Text == "共享视频" && shelf.MoreButton.IsVisible &&
                shelf.Route.Text == "全部设备" && LoadedImage(shelf.Hardware),
                "Mac card opens the shared video shelf with a route back and device details");
            Capture(visual, Path.Combine(folder, "device-peer.jpg"));
            var replacement = Computer(10, mac.Name);
            window.RenderDevices(new[] { replacement }, local);
            Layout();
            check(shelf.Status.Text == "离线" && shelf.NoticeText.Text.Contains("已离线") &&
                !shelf.Movies.IsVisible && !shelf.OutputButton.IsVisible,
                "An offline Mac cannot be replaced by another computer of the same name");
            Click(shelf.MoreButton);
            check(window.DialogShade.IsVisible && window.DialogTitle.Text == "设备已离线" && !settings.IsVisible,
                "stale computer details cannot expose grants for the replacement");
            Click(window.Dismiss);
            window.RenderDevices(new[] { mac, replacement }, local);
            Layout();
            check(shelf.Status.Text == "在线" && window.DeviceList.Items.OfType<HomeDevice>()
                .Single(d => d.Id == mac.Id).Caption.Contains(mac.ShortId),
                "return of the original Mac restores its shelf and distinguishes duplicate names by ID");
            mac.RemoteAccess = PeerAccess.None;
            window.RenderDevices(new[] { mac, replacement }, local);
            Layout();
            check(shelf.Status.Text == "未授权" && shelf.NoticeText.Text.Contains("未允许") && !shelf.Movies.IsVisible,
                "access revocation refreshes the shelf even when device names have not changed");
            Click(shelf.MoreButton);
            check(settings.IsVisible && settings.Permissions.IsVisible && !settings.Page.IsVisible &&
                settings.Description.Text.Contains(mac.ShortId) && Equals(settings.Description.ToolTip, mac.Id) &&
                !settings.ControlGrant.IsEnabled && !settings.PeerAdvanced.IsEnabled,
                "peer details retain the selected ID and cannot grant access without an active peer host");
            Click(settings.ClosePopup);
            check(!settings.IsVisible && shelf.IsVisible, "closing peer details returns to the same shelf");
            mac.RemoteAccess = PeerAccess.Control;
            window.RenderDevices(new[] { mac, replacement }, local);
            Layout();
            check(shelf.Status.Text == "在线", "restored access clears the permission notice");
            Click(shelf.BackButton);
            check(AtHome(), "Back from the shared video shelf returns to devices");

            // Selecting another TV must also switch to its own service.
            var other = Television(3, "卧室电视");
            found = new[] { tv, other };
            Click(window.HomeRefresh);
            window.RenderDevices(new[] { mac }, local);
            Layout();
            Click(Cards().Single(b => b.DataContext is HomeDevice { Kind: HomeDeviceKind.Local }));
            check(shelf.IsVisible && !settings.IsVisible && shelf.DeviceName.Text == local &&
                shelf.SectionTitle.Text == "本机片库" && shelf.Route.Text == "全部设备" && shelf.NoticeButton.IsVisible,
                "local card opens the local library even with a preselected television");
            Click(shelf.SettingsButton);
            check(settings.Page.IsVisible && settings.Folders.IsVisible && !shelf.IsEnabled &&
                settings.MachineName.Text.Length > 0 && settings.MachineName.Text != tv.Name && settings.MachineName.Text != other.Name,
                "a preselected TV never replaces the computer in local settings");
            Click(settings.ReturnHome);
            check(shelf.IsVisible && shelf.IsEnabled && !settings.IsVisible, "local settings return to the same library");
            Click(shelf.BackButton);
            check(AtHome(), "local library returns to all devices");
            check(window.DeviceList.Items.OfType<HomeDevice>().All(d => d.Kind != HomeDeviceKind.TV) &&
                window.TVs.Items.Count == 2, "neither of the two discovered TVs creates a home card");
            Click(window.FindButton);
            Click(window.DialogOptions.Children.OfType<Button>().Single(b => AutomationProperties.GetName(b) == "本地文件投屏"));
            check(window.CastPage.IsVisible && window.TVs.IsVisible && window.TVs.IsEnabled,
                "help still opens the local file casting page and TV picker");
            window.TVs.SelectedItem = window.TVs.Items.OfType<Renderer>().Single(d => d.IP == other.IP);
            Layout();
            check(window.CastPage.IsVisible && !window.HomePage.IsVisible && !shelf.IsVisible && !settings.IsVisible &&
                window.TVs.SelectedItem is Renderer selected && selected.IP == other.IP &&
                window.Services.SelectedItem is Renderer service && service.Control == other.Control,
                "classic file casting uses the selected TV and its own service");
            Capture(visual, Path.Combine(folder, "device-tv.jpg"));
            found = new[] { tv };
            Click(window.RefreshButton);
            check(window.TVs.Items.Count == 1 && window.TVs.Items[0] is Renderer row && row.IP == tv.IP &&
                window.TVs.SelectedItem == null && window.Services.SelectedItem == null && !window.CastButton.IsEnabled,
                "Refresh cannot silently redirect a cast to another TV");
            Click(window.CastBack);
            check(AtHome(), "Back from casting returns to devices");

            window.RenderDevices(Enumerable.Range(4, 5).Select(i => Computer(i, $"Mac {i}")), local);
            Layout();
            cards = Cards();
            var scroll = Descendants<ScrollViewer>(window.HomePage).FirstOrDefault(s => s.ScrollableHeight > 0);
            check(cards.Length == 8 && scroll != null, "Six computers and two online cards occupy a scrollable home page");
            scroll!.ScrollToBottom();
            Layout();
            var last = cards.Last();
            double top = last.TranslatePoint(new Point(0, 0), scroll).Y;
            check(scroll.VerticalOffset > 0 && top >= -1 && top + last.ActualHeight <= scroll.ActualHeight + 1,
                "Scrolling reaches the last card without clipping it");
        }
        finally { window.Close(); }
    }

    private static PeerDevice Computer(int number, string name) => new(number.ToString("x8").PadRight(32, '0'), name)
    {
        Platform = "Mac", Address = IPAddress.Parse($"127.0.0.{number}"),
        RemoteAccess = PeerAccess.Control, LastSeen = PeerPacket.Now
    };

    private static Renderer Television(int number, string name) => new(name, "MiTVCast", "MiTVCast TV",
        IPAddress.Loopback, new Uri($"ws://127.0.0.{number}:16888/player"), "MiTVCast/1");

    private static bool LoadedImage(Image image) => image.Source is { Width: > 0, Height: > 0 };

    internal static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var item in Descendants<T>(child)) yield return item;
        }
    }

    internal static void Capture(FrameworkElement visual, string file)
    {
        var image = new RenderTargetBitmap((int)Math.Round(visual.ActualWidth), (int)Math.Round(visual.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        var jpeg = new JpegBitmapEncoder { QualityLevel = 91 };
        jpeg.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(file);
        jpeg.Save(stream);
    }
}
