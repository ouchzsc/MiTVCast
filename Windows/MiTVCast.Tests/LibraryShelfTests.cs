using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MiTVCast.Tests;

internal static class LibraryShelfTests
{
    internal static void Run(string folder, Action<bool, string> check)
    {
        var samples = new[]
        {
            (name: "去看海的夏天.mp4", duration: 768, label: "12:48"),
            (name: "森林里的周末.MKV", duration: 522, label: "08:42"),
            (name: "山城夜色.mov", duration: 349, label: "05:49")
        };
        var peer = new PeerDevice(new string('a', 32), "随身 MacBook") { Address = IPAddress.Loopback, Platform = "Mac" };
        var tv = new Renderer("客厅电视", "MiTVCast", "MiTVCast TV", IPAddress.Loopback,
            new Uri("ws://127.0.0.2:18765/player"), "MiTVCast/1");
        var devices = HomeDevice.Build(new[] { peer }, new[] { tv }, "书房电脑");
        var mac = devices.Single(d => d.Kind == HomeDeviceKind.Peer);
        var local = devices.Single(d => d.Kind == HomeDeviceKind.Local);
        var screen = devices.Single(d => d.Kind == HomeDeviceKind.TV);
        var shelf = new LibraryShelf();
        var window = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Top = -20000, Left = -20000,
            Width = 936, Height = 594, Content = shelf
        };
        var calls = new List<string>();
        shelf.Back += () => calls.Add("back");
        shelf.Manage += () => calls.Add("settings");
        shelf.Help += () => calls.Add("help");
        shelf.Details += () => calls.Add("details");
        shelf.Classic += () => calls.Add("classic");
        shelf.ChooseOutput += () => calls.Add("output");
        shelf.Retry += () => calls.Add("retry");
        shelf.PickItem += id => calls.Add(id);
        shelf.PickComputer += key => calls.Add(key);
        shelf.Page += start => calls.Add("page-" + start);
        void Layout() => window.Dispatcher.Invoke(window.UpdateLayout, DispatcherPriority.Background);
        void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        bool HasText(DependencyObject element, string text) =>
            Children<TextBlock>(element).Any(block => block.IsVisible && block.Text == text);
        Button Find(DependencyObject root, string name) =>
            Children<Button>(root).Single(b => AutomationProperties.GetName(b) == name);
        void Show(LibraryPage page, string label = "")
        {
            shelf.ShowVideos(mac, "全部设备", label, "这台电脑", page.Total, page.Offset, page.Items);
            Layout();
        }
        void Capture(string name)
        {
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(Render(shelf, (int)Math.Round(shelf.ActualWidth), (int)Math.Round(shelf.ActualHeight))));
            using var file = File.Create(Path.Combine(folder, name));
            png.Save(file);
        }

        var root = Path.Combine(Path.GetFullPath(folder), "shelf-" + Guid.NewGuid().ToString("N"));
        var series = Path.Combine(root, "远行手记.2026");
        var files = new List<string>();
        void Add(string directory, string name)
        {
            string file = Path.Combine(directory, name);
            File.WriteAllBytes(file, new byte[] { 1 });
            files.Add(file);
        }
        Directory.CreateDirectory(root);
        try
        {
            window.Show();
            foreach (var sample in samples) Add(root, sample.name);
            var library = new VideoLibrary(root);
            var page = library.Page("", 0, default);
            Show(page);
            check(shelf.DeviceName.Text == peer.Name && shelf.SectionTitle.Text == "共享视频" &&
                shelf.SectionNote.Text == "3 个视频" && !shelf.Pager.IsVisible && !shelf.Notice.IsVisible &&
                shelf.Hardware.Source is { Width: > 0 } && shelf.OutputLabel.Text == "在这台电脑上播放",
                "library shows source, artwork, exact video count and playback destination");
            var buttons = samples.Select(sample => Find(shelf.Movies, sample.name)).ToArray();
            for (int i = 0; i < samples.Length; i++)
            {
                var sample = samples[i];
                string id = page.Items.Single(item => item.Name == sample.name).Id;
                check(HasText(buttons[i], Path.GetFileNameWithoutExtension(sample.name)) &&
                    AutomationProperties.GetAutomationId(buttons[i]) == id,
                    "movie title hides only the final media extension and keeps its exact file identity");
                shelf.SetPreview(id, Poster(i), 0);
                shelf.SetPreview(id, null, sample.duration);
            }
            Layout();
            check(buttons.Select((b, i) => HasText(b, samples[i].label) &&
                Children<Border>(b).Any(border => border.Background is ImageBrush { ImageSource: BitmapSource })).All(ok => ok),
                "separate JPEG and duration updates render on the correct movie tiles");
            check(buttons.Select(b => b.TranslatePoint(new Point(), shelf).Y).Distinct().Count() == 1 &&
                buttons.All(b => b.ActualWidth > 200 && b.TranslatePoint(new Point(0, b.ActualHeight), shelf).Y <= shelf.ActualHeight + 1),
                "three movie tiles and full captions fit the default Windows viewport");
            Capture("library-videos.png");
            shelf.SetPreview(AutomationProperties.GetAutomationId(buttons[0]), null, 3723);
            Layout();
            check(HasText(buttons[0], "1:02:03"), "hour-long content keeps minutes and seconds");
            Click(buttons[1]);
            Click(shelf.MoreButton);
            Click(shelf.OutputButton);
            Click(shelf.HelpButton);
            Click(shelf.SettingsButton);
            Click(shelf.BackButton);
            check(calls.SequenceEqual(new[] { page.Items.Single(i => i.Name == samples[1].name).Id,
                "details", "output", "help", "settings", "back" }), "video and navigation controls deliver distinct events");

            calls.Clear();
            shelf.ShowSources(screen, new[] { mac, local }, true);
            Layout();
            var first = Find(shelf.Sources, local.Name);
            var second = Find(shelf.Sources, mac.Name);
            check(shelf.Sources.Items.Count == 2 && shelf.SectionTitle.Text == "在客厅电视上看" &&
                first.TranslatePoint(new Point(), shelf).X < second.TranslatePoint(new Point(), shelf).X &&
                HasText(first, "本机 · 浏览共享视频") && HasText(second, "浏览共享视频") &&
                shelf.ClassicButton.IsVisible && !shelf.Movies.IsVisible && !shelf.OutputButton.IsVisible && !shelf.MoreButton.IsVisible,
                "TV source picker shows the local computer first and keeps classic file casting accessible");
            Capture("library-sources.png");
            Click(first);
            Click(second);
            Click(shelf.ClassicButton);
            check(calls.SequenceEqual(new[] { local.Key, mac.Key, "classic" }), "source picker routes device keys and classic casting");
            shelf.ShowSources(screen, new[] { local, mac }, false);
            Layout();
            check(HasText(Find(shelf.Sources, local.Name), "本机 · 暂未共享"), "disabled sharing is visible in the TV picker");

            shelf.ShowMessage(local, screen.Name, "这台电脑还没有共享视频。", true);
            Layout();
            check(shelf.NoticeButton.IsVisible && shelf.Route.Text == screen.Name && !shelf.Sources.IsVisible &&
                Equals(shelf.NoticeButton.Content, "管理共享"), "unshared local library offers settings with a route back to the TV");
            Capture("library-empty.png");
            Click(shelf.NoticeButton);
            check(calls.Last() == "settings", "empty-state link opens sharing settings");
            shelf.ShowMessage(mac, "全部设备", "正在读取共享视频…", false);
            Layout();
            check(shelf.Busy.IsIndeterminate && shelf.Busy.IsVisible && !shelf.NoticeButton.IsVisible,
                "loading does not expose a second concurrent retry");
            shelf.ShowMessage(mac, "全部设备", "无法读取共享视频。", false);
            Layout();
            Click(shelf.NoticeButton);
            check(!shelf.Busy.IsVisible && calls.Last() == "retry", "failed read offers a retry instead of local settings");

            Directory.CreateDirectory(series);
            Show(library.Page("", 0, default));
            var directory = Find(shelf.Movies, Path.GetFileName(series));
            Click(directory);
            string parent = calls.Last();
            check(HasText(directory, "远行手记.2026") && parent == AutomationProperties.GetAutomationId(directory),
                "folder titles retain dots and navigate by opaque ID");
            Show(library.Page(parent, 0, default), Path.GetFileName(series));
            check(shelf.Notice.IsVisible && !shelf.Movies.IsVisible && !shelf.Pager.IsVisible &&
                shelf.SectionTitle.Text == "远行手记.2026", "empty folder replaces the previous page");
            for (int n = 1; n <= VideoLibrary.PageSize + 1; n++) Add(series, $"周末旅行.第{n}集.mp4");
            Show(library.Page(parent, 0, default), Path.GetFileName(series));
            check(shelf.Pager.IsVisible && !shelf.PreviousButton.IsEnabled && shelf.NextButton.IsEnabled &&
                shelf.Scroller.ScrollableHeight > 0 && shelf.Movies.Items.Count == 32 &&
                HasText(Find(shelf.Movies, "周末旅行.第2集.mp4"), "周末旅行.第2集"),
                "first page of 32 entries scrolls and disables previous page");
            shelf.Scroller.ScrollToBottom();
            Layout();
            Click(shelf.NextButton);
            check(calls.Last() == "page-32" && shelf.Scroller.VerticalOffset > 0, "next page requests offset 32");
            Show(library.Page(parent, 32, default), Path.GetFileName(series));
            check(!shelf.NextButton.IsEnabled && shelf.PreviousButton.IsEnabled && shelf.PageLabel.Text == "2 / 2" &&
                shelf.Movies.Items.Count == 1 && shelf.Scroller.VerticalOffset == 0, "last page resets scrolling and disables next");
            Click(shelf.PreviousButton);
            check(calls.Last() == "page-0", "previous page requests offset zero");
        }
        finally
        {
            window.Close();
            foreach (string file in files) File.Delete(file);
            if (Directory.Exists(series)) Directory.Delete(series);
            Directory.Delete(root);
        }
    }

    private static IEnumerable<T> Children<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var nested in Children<T>(child)) yield return nested;
        }
    }

    private static RenderTargetBitmap Render(Visual visual, int width, int height)
    {
        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        return target;
    }

    // Synthetic illustrations for the offline fixture only. No Shell or video decoder required.
    private static byte[] Poster(int index)
    {
        var sky = new[] { "#368DAD", "#75A292", "#373A68" };
        var glow = new[] { "#FFDEAB", "#F2E6A2", "#F68666" };
        var land = new[] { "#134877", "#0D3834", "#17182E" };
        Color Tone(string hex) => (Color)ColorConverter.ConvertFromString(hex);
        var ink = new SolidColorBrush(Tone(land[index]));
        var drawing = new DrawingVisual();
        using (var dc = drawing.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(Tone(sky[index]), Tone(glow[index]), 90), null, new Rect(0, 0, 384, 216));
            dc.DrawEllipse(Brushes.LemonChiffon, null, new Point(258 - 57 * index, 81), 23, 23);
            dc.DrawGeometry(ink, null, Geometry.Parse("M0 156 L65 95 L142 146 L186 128 L241 149 L312 110 L384 136 V216 H0Z"));
            var random = new Random(31);
            if (index == 0)
            {
                dc.DrawRectangle(new LinearGradientBrush(Tone("#43ABB8"), Tone("#05476B"), 90), null, new Rect(0, 151, 384, 65));
                for (int i = 0; i < 110; i++)
                    dc.DrawRectangle(Brushes.LightCyan, null, new Rect(random.Next(384), random.Next(152, 215), random.Next(3, 20), 0.6));
            }
            else if (index == 1)
            {
                for (int x = 0; x < 410; x += 12)
                {
                    dc.PushTransform(new TranslateTransform(x, random.Next(36, 138)));
                    dc.DrawGeometry(ink, null, Geometry.Parse("M0 0 L-13 46 L-7 43 L-19 76 L-12 72 L-23 112 H23 L12 72 L19 76 L7 43 L13 46Z"));
                    dc.Pop();
                }
            }
            else
            {
                for (int x = 0; x < 384; x += 19)
                {
                    int y = random.Next(72, 170);
                    dc.DrawRectangle(ink, null, new Rect(x, y, 17, 216 - y));
                    for (int floor = y + 5; floor < 209; floor += 9)
                        dc.DrawRectangle(Brushes.PeachPuff, null, new Rect(x + random.Next(2, 12), floor, 4, 2));
                }
            }
        }
        var jpeg = new JpegBitmapEncoder { QualityLevel = 78 };
        jpeg.Frames.Add(BitmapFrame.Create(Render(drawing, 384, 216)));
        using var stream = new MemoryStream();
        jpeg.Save(stream);
        return stream.ToArray();
    }
}
