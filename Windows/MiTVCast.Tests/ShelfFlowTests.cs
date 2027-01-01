using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MiTVCast.Tests;

internal static class ShelfFlowTests
{
    // The TV and video server communicate on loopback. No LAN discovery or installed profile.
    private sealed class Offline : IPeerLink
    {
        public bool Ready => false;
        public event Action<byte[], IPAddress>? Received { add { } remove { } }
        public void Stop() { }
        public void Discover(byte[] find) => throw new InvalidOperationException("Unexpected discovery");
        public void Send(IPAddress address, byte[] packet) => throw new InvalidOperationException("Unexpected peer request");
    }

    internal static async Task RunAsync(string folder, Action<bool, string> check)
    {
        const string local = "书房电脑", firstTitle = "海岸之旅", secondTitle = "森林漫步";
        var sandbox = Path.Combine(Path.GetFullPath(folder), "shelf-flow-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(sandbox, "家庭影片");
        var profile = Path.Combine(sandbox, "library.bin");
        var firstFile = Path.Combine(root, firstTitle + ".mp4");
        var secondFile = Path.Combine(root, secondTitle + ".mp4");
        var sample = Path.Combine(folder, "sample.mp4");
        using var tv = new SocketTV();
        using var peers = new PeerHost(Path.Combine(sandbox, "peers.bin"), (_, _) => Task.FromResult(""), new Offline());
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
            { Timeout = TimeSpan.FromSeconds(5) };
        MainWindow window = new MainWindow(_ => Task.FromResult(new[] { tv.Target }), Path.Combine(sandbox, "tv.json"), deviceName: local)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Top = -20000, Left = -20000,
            ShowActivated = false, ShowInTaskbar = false
        };
        LibraryShelf shelf = window.Shelf;
        var viewer = window.Viewer;
        void Layout() => window!.Dispatcher.Invoke(window.UpdateLayout, DispatcherPriority.Background);
        void Click(Button button)
        {
            if (!button.IsVisible || !button.IsEnabled) throw new InvalidOperationException("Unavailable button: " + button.Name);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout();
        }
        async Task Until(Func<bool> ready, string step)
        {
            var timer = Stopwatch.StartNew();
            while (!ready())
            {
                if (timer.ElapsedMilliseconds > 9000)
                    throw new TimeoutException(step + ": " + (window!.DialogShade.IsVisible ? window.DialogTitle.Text : shelf!.NoticeText.Text));
                await Task.Delay(30);
            }
            Layout();
        }
        Button Movie(string title) => Buttons(shelf).Single(b => b.IsVisible && AutomationProperties.GetName(b) == title + ".mp4");
        Button Option(string name) => window.DialogOptions.Children.OfType<Button>().Single(b => AutomationProperties.GetName(b) == name);
        Button Cancel() => Buttons(window.DialogActions).Single(b => Equals(b.Content, "取消"));
        Task Ready() => Until(() => shelf.IsVisible && shelf.Movies.IsVisible && shelf.IsEnabled &&
            Buttons(shelf).Count(b => b.IsVisible && AutomationProperties.GetHelpText(b) == "00:05") == 2, "two FFmpeg previews");
        void ExpectConfirm(string title)
        {
            Click(Movie(title));
            check(window.DialogShade.IsVisible && window.DialogActions.IsVisible && !window.PageStack.IsEnabled &&
                window.DialogTitle.Text.Contains(tv.Target.Name) && window.DialogCopy.Text.Contains(local) &&
                window.DialogCopy.Text.Contains(title), "TV confirmation identifies source, destination and " + title);
        }

        async Task<string> Load(SocketTV.Connection socket, string title, int elapsed)
        {
            var load = new TVMessage(await socket.ReadAsync());
            string url = load.Text("url") ?? "";
            var uri = new Uri(url, UriKind.Absolute);
            if (uri.Scheme != "http" || uri.Host != IPAddress.Loopback.ToString())
                throw new InvalidOperationException("TV media URL must be local to the fixture");
            check(load.Operation == "load" && load.Text("title") == title &&
                (await http.GetByteArrayAsync(uri)).SequenceEqual(File.ReadAllBytes(sample)),
                "simulated TV loads the selected title and receives the entire silent sample");
            await socket.SendAsync(new { op = "state", state = "PLAYING", elapsed, duration = 5, url });
            await Until(() => viewer.IsVisible && viewer.MovieTitle.Text == title &&
                viewer.Elapsed.Text == $"00:0{elapsed}" && viewer.DurationLabel.Text == "00:05", "remote playback state");
            check(viewer.Origin.Text.Contains(local) && viewer.Destination.Text.Contains(tv.Target.Name) &&
                viewer.EndButton.IsEnabled && !shelf.IsVisible && !window.CastPage.IsVisible && !window.DialogShade.IsVisible,
                "remote viewer for " + title + " shows origin and selected TV with active stop control");
            return url;
        }

        Directory.CreateDirectory(root);
        try
        {
            File.Copy(sample, firstFile);
            File.Copy(sample, secondFile);
            using var library = new DesktopLibrary(window, peers, profile);
            library.Share(root);
            window.AttachLibrary(library);
            window.Show();
            Layout();
            var visual = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
            window.Width += 936 - visual.ActualWidth;
            window.Height += 594 - visual.ActualHeight;
            window.RenderDevices(Array.Empty<PeerDevice>(), local);
            Layout();

            check(window.TVs.Items.Count == 1 && window.DeviceList.Items.OfType<HomeDevice>()
                .Select(card => card.Key).SequenceEqual(new[] { "local", "live", "vod" }),
                "an online TV stays available as a destination without a home card");
            Click(Buttons(window.DeviceList).Single(b => b.DataContext is HomeDevice { Kind: HomeDeviceKind.Local }));
            await Ready();
            check(shelf.Route.Text == "全部设备" && shelf.DeviceName.Text == local &&
                shelf.OutputLabel.Text == "在这台电脑上播放", "an online TV does not override the local default");
            Click(shelf.OutputButton);
            Click(Option(tv.Target.Name));
            check(shelf.OutputLabel.Text == "在" + tv.Target.Name + "上播放", "the library selects the discovered TV");
            Click(shelf.OutputButton);
            check(window.DialogShade.IsVisible && window.DialogOptions.Children.Count == 2 &&
                ((TextBlock)Option(tv.Target.Name).Content).Text.Contains("✓"), "output picker marks the selected TV");
            Capture(visual, Path.Combine(folder, "library-output.png"));
            Click(Option("这台电脑"));
            check(!window.DialogShade.IsVisible && shelf.OutputLabel.Text == "在这台电脑上播放" &&
                shelf.Route.Text == "全部设备", "switching output preserves the route back to the device list");
            Click(shelf.OutputButton);
            Click(Option(tv.Target.Name));

            string id = AutomationProperties.GetAutomationId(Movie(firstTitle));
            ExpectConfirm(firstTitle);
            Capture(visual, Path.Combine(folder, "library-confirm.png"));
            Click(Cancel());
            check(!window.DialogShade.IsVisible && shelf.IsVisible && !viewer.IsVisible &&
                !(await library.ControlAsync(null, id, "state")).Active, "cancelling leaves the first cast inactive");
            ExpectConfirm(firstTitle);
            var accepting = tv.AcceptAsync();
            Click(window.DialogAccept);
            using var first = await accepting;
            string previous = await Load(first, firstTitle, 1);
            Capture(visual, Path.Combine(folder, "library-playing.png"));

            Click(viewer.ReturnButton);
            await Ready();
            check(!viewer.IsVisible && (await library.ControlAsync(null, id, "state")).Active,
                "returning to the shelf keeps the TV playing");
            Click(shelf.BackButton);
            check(window.HomePage.IsVisible && window.ResumeCast.IsVisible && Equals(window.ResumeCast.Content, "返回播放"),
                "home offers a way back to active playback without the TV card");
            Click(window.ResumeCast);
            check(viewer.IsVisible && viewer.EndButton.IsEnabled && viewer.MovieTitle.Text == firstTitle,
                "return to playback restores the active title and stop control");
            Click(viewer.ReturnButton);
            await Ready();
            ExpectConfirm(secondTitle);
            Click(Cancel());
            check((await library.ControlAsync(null, id, "state")).Active && !window.DialogShade.IsVisible,
                "cancelling replacement leaves the first title playing");
            ExpectConfirm(secondTitle);
            Capture(visual, Path.Combine(folder, "library-replace.png"));
            accepting = tv.AcceptAsync();
            Click(window.DialogAccept);
            check(new TVMessage(await first.ReadAsync()).Operation == "stop", "confirmed replacement stops the previous session");
            using var second = await accepting;
            string current = await Load(second, secondTitle, 2);
            check(previous != current && !(await library.ControlAsync(null, id, "state")).Active,
                "replacement gets a new stream and the previous selection cannot control it");
            Click(viewer.EndButton);
            check(new TVMessage(await second.ReadAsync()).Operation == "stop", "stop reaches the replacement TV session");
            await Ready();
            check(!viewer.IsVisible && !window.DialogShade.IsVisible && shelf.DeviceName.Text == local &&
                shelf.Route.Text == "全部设备" && shelf.OutputLabel.Text.Contains(tv.Target.Name),
                "stop returns to the same library with its TV destination");

            Click(shelf.BackButton);
            check(window.HomePage.IsVisible && !window.ResumeCast.IsVisible, "stop removes the home playback shortcut");
            Click(Buttons(window.DeviceList).Single(b => b.DataContext is HomeDevice { Kind: HomeDeviceKind.Local }));
            await Ready();
            check(shelf.Route.Text == "全部设备" && shelf.SectionTitle.Text == "本机片库" &&
                shelf.OutputLabel.Text == "在这台电脑上播放" && !window.LocalSettings.IsVisible,
                "local entry clears the previous TV output and defaults to this computer");
            Click(Movie(firstTitle));
            await Until(() => viewer.IsVisible && viewer.MovieTitle.Text == firstTitle && viewer.EndButton.IsEnabled,
                "local library opens the player");
            check(viewer.Origin.Text.Contains(local) && viewer.Destination.Text == "在这台电脑上播放" &&
                !window.DialogShade.IsVisible && !shelf.IsVisible && !(await library.ControlAsync(null, id, "state")).Active,
                "local entry plays directly on the source computer without a TV action");
            Click(viewer.ReturnButton);
            await Ready();
            check(!viewer.IsVisible && shelf.Route.Text == "全部设备" && shelf.OutputLabel.Text == "在这台电脑上播放" &&
                viewer.VideoHost.Children.Count == 0, "Back closes local playback and restores the original shelf");
            Click(shelf.BackButton);
            check(window.HomePage.IsVisible && !shelf.IsVisible, "local library returns directly to device selection");

            library.SelectLocalFolder(Directory.CreateDirectory(Path.Combine(sandbox, "空目录")).FullName);
            Click(Buttons(window.DeviceList).Single(b => b.DataContext is HomeDevice { Kind: HomeDeviceKind.Local }));
            await Until(() => shelf.NoticeButton.IsVisible && shelf.MoreButton.IsVisible, "empty personal folder");
            Click(shelf.MoreButton);
            Click(Option("回到电脑共享目录"));
            await Ready();
            check(library.BrowseRoot == root && library.Root == root && !window.DialogShade.IsVisible,
                "local folder options return to the configured library without changing access");
            Click(shelf.BackButton);
            library.Stop();
            window.Sharing.Pause();
            window.Sharing.Start(root, tv.Target);
            Click(Buttons(window.DeviceList).Single(b => b.DataContext is HomeDevice { Kind: HomeDeviceKind.Local }));
            await Ready();
            check(library.Root == null && library.BrowseRoot == root && !File.Exists(profile) &&
                shelf.OutputLabel.Text == "在这台电脑上播放", "local shelf uses the TV folder offline without granting computer access");
            Click(shelf.BackButton);
            window.Sharing.Stop();
            Click(Buttons(window.DeviceList).Single(b => b.DataContext is HomeDevice { Kind: HomeDeviceKind.Local }));
            check(library.BrowseRoot == null && shelf.NoticeButton.IsVisible && !shelf.Movies.IsVisible,
                "a removed TV folder is no longer used as the local default");
        }
        finally
        {
            window.Close();
            File.Delete(firstFile);
            File.Delete(secondFile);
            File.Delete(profile);
            var empty = Path.Combine(sandbox, "空目录");
            if (Directory.Exists(empty)) Directory.Delete(empty);
            Directory.Delete(root);
            Directory.Delete(sandbox);
        }
    }

    private static IEnumerable<Button> Buttons(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Button button) yield return button;
            else foreach (var nested in Buttons(child)) yield return nested;
        }
    }

    private static void Capture(FrameworkElement visual, string path)
    {
        var bitmap = new RenderTargetBitmap((int)Math.Round(visual.ActualWidth), (int)Math.Round(visual.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path);
        png.Save(output);
    }
}
