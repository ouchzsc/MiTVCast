using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MiTVCast.Tests;

internal static class DeviceHomeTests
{
    internal static void Run(string folder, Action<bool, string> check)
    {
        const string local = "书房电脑";
        var mac = Computer(1, "随身 MacBook");
        var tv = Television(2, "客厅电视");
        var found = Array.Empty<Renderer>();
        var window = new MainWindow(_ => Task.FromResult(found),
            Path.Combine(folder, $"home-{Guid.NewGuid():N}.json"))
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
        bool AtHome() => window.HomePage.IsVisible && window.CastPage.Visibility == Visibility.Collapsed &&
            window.DetailPage.Visibility == Visibility.Collapsed;
        try
        {
            window.Show();
            Layout();
            var visual = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
            window.Width += 936 - visual.ActualWidth;
            window.Height += 594 - visual.ActualHeight;
            window.RenderDevices(Array.Empty<PeerDevice>(), local);
            Layout();
            var cards = Cards();
            check(AtHome() && cards.Length == 1 && cards[0].DataContext is HomeDevice
                { Kind: HomeDeviceKind.Local, Name: local }, "WPF starts on the local computer without discovered devices");
            check(window.HomeMark.IsVisible && LoadedImage(window.HomeMark), "WPF loads the embedded home mark");
            Click(cards[0]);
            check(window.DetailTitle.Text == local && window.LocalActions.IsVisible && window.LocalShare.IsVisible &&
                !window.PeerActions.IsVisible, "Local device shows its own name, casting and sharing options");
            Click(window.DetailBack);
            Click(window.FindButton);
            check(window.FindActions.IsVisible && window.ManualTV.IsEnabled && !window.LocalActions.IsVisible,
                "Connection help offers manual TV entry even when no TV was discovered");
            Click(window.DetailBack);

            found = new[] { tv };
            Click(window.RefreshButton);
            window.RenderDevices(new[] { mac }, local);
            Layout();
            cards = Cards();
            var devices = cards.Select(card => (HomeDevice)card.DataContext).ToArray();
            check(devices.Select(d => d.Kind).SequenceEqual(new[] { HomeDeviceKind.Peer, HomeDeviceKind.TV, HomeDeviceKind.Local }) &&
                devices[0].Id == mac.Id && devices[1].Id == tv.IP && devices[2].Name == local,
                "WPF presents the Mac, TV and local Windows computer in order");
            check(cards.All(card => card.IsVisible && Descendants<Image>(card).Any(LoadedImage)) &&
                cards.All(card => Descendants<TextBlock>(card).Any(t => t.Text == ((HomeDevice)card.DataContext).DisplayName)),
                "WPF renders device artwork and binds the name on every card");
            Capture(visual, Path.Combine(folder, "device-home.jpg"));

            Click(cards[0]);
            check(window.DetailPage.IsVisible && !window.HomePage.IsVisible && !window.CastPage.IsVisible &&
                window.DetailTitle.Text == mac.Name, "Mac card opens its computer details");
            Capture(visual, Path.Combine(folder, "device-peer.jpg"));
            var replacement = Computer(10, mac.Name);
            window.RenderDevices(new[] { replacement }, local);
            Layout();
            check(window.DetailCaption.Text.Contains("已离线") && !window.QuickActions.IsEnabled && !window.MoreActions.IsEnabled,
                "An offline Mac cannot be replaced by another computer of the same name");
            mac.RemoteAccess = PeerAccess.None;
            window.RenderDevices(new[] { mac, replacement }, local);
            Layout();
            check(window.DetailCaption.Text.Contains(mac.ShortId) && !window.QuickActions.IsEnabled && window.MoreActions.IsEnabled,
                "Duplicate peers show a short ID and disabled control permissions are respected");
            mac.RemoteAccess = PeerAccess.Control;
            window.RenderDevices(new[] { mac, replacement }, local);
            Layout();
            check(window.QuickActions.IsEnabled, "Permissions refresh even when no device name changes");
            Click(window.DetailBack);
            check(AtHome(), "Back from computer details returns to devices");

            // Offer two TVs so opening the casting page with the previous
            // default would not pass the selection check by accident.
            var other = Television(3, "卧室电视");
            found = new[] { tv, other };
            Click(window.RefreshButton);
            Click(Cards().Single(b => b.DataContext is HomeDevice { Kind: HomeDeviceKind.Local }));
            check(window.DetailTitle.Text == Environment.MachineName && window.LocalActions.IsVisible,
                "Preselected TV never replaces the local computer in details");
            Click(window.DetailBack);
            Click(Cards().Single(b => b.DataContext is HomeDevice { Kind: HomeDeviceKind.TV } d && d.Id == other.IP));
            check(window.CastPage.IsVisible && !window.HomePage.IsVisible && !window.DetailPage.IsVisible &&
                window.TVs.SelectedItem is Renderer selected && selected.IP == other.IP &&
                window.Services.SelectedItem is Renderer service && service.Control == other.Control,
                "TV card opens casting with the chosen TV and service");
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
            check(cards.Length == 7 && scroll != null, "Seven devices occupy a scrollable home page");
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

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var item in Descendants<T>(child)) yield return item;
        }
    }

    private static void Capture(FrameworkElement visual, string file)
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
