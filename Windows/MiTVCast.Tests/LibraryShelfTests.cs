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
        shelf.ChooseFolder += () => calls.Add("folder");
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
        void Show(LibraryPage page, string label = "", bool episodeView = false)
        {
            shelf.ShowVideos(mac, "全部设备", label, "这台电脑", page.Total, page.Offset, page.Items, episodeView);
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
            var ids = samples.Select(s => page.Items.Single(i => i.Name == s.name).Id).ToArray();
            var buttons = samples.Select(sample => Find(shelf, sample.name)).ToArray();
            for (int i = 0; i < samples.Length; i++)
            {
                var sample = samples[i];
                check(HasText(buttons[i] == shelf.HeroButton ? shelf.Feature : buttons[i], Path.GetFileNameWithoutExtension(sample.name)) &&
                    AutomationProperties.GetAutomationId(buttons[i]) == ids[i],
                    "title hides only the final media extension and keeps its exact file identity");
                shelf.SetPreview(ids[i], Poster(i), 0);
                shelf.SetPreview(ids[i], null, sample.duration);
            }
            Layout();
            check(buttons.Select((b, i) => AutomationProperties.GetHelpText(b) == samples[i].label &&
                shelf.PreviewFor(ids[i]) is BitmapSource).All(ok => ok) && shelf.Backdrop.Source != null,
                "separate JPEG and duration updates render on the correct cards and feature");
            check(shelf.Feature.IsVisible && buttons.Count(b => b == shelf.HeroButton) == 1 &&
                shelf.Movies.Items.Count == samples.Length - 1 && HasText(shelf.HeroButton, "播放") &&
                buttons.All(b => b.IsVisible && b.ActualWidth > 100 && b.TranslatePoint(new Point(0, b.ActualHeight), shelf).Y <= shelf.ActualHeight + 1),
                "the feature appears only once above the first visible row of cards");
            Capture("library-videos.png");
            var hd = BitmapSource.Create(1920, 1080, 96, 96, PixelFormats.Bgr24, null, new byte[1920 * 1080 * 3], 1920 * 3);
            hd.Freeze();
            var other = ids.First(id => id != shelf.FeaturedId);
            shelf.SetBackdrop(other, hd);
            shelf.SetBackdrop(shelf.FeaturedId!, hd);
            Layout();
            check(shelf.Backdrop.Source == hd && shelf.PreviewFor(other) != hd,
                "only the visible feature accepts its own HD background");
            shelf.SetPreview(ids[0], null, 3723);
            Layout();
            check(AutomationProperties.GetHelpText(buttons[0]) == "1:02:03", "hour-long content keeps minutes and seconds");
            Click(buttons[1]);
            check(shelf.CompactDetails.IsVisible && !shelf.MoreButton.IsVisible, "The compact header exposes device permissions");
            Click(shelf.CompactDetails);
            Click(shelf.OutputButton);
            Click(shelf.HelpButton);
            Click(shelf.SettingsButton);
            Click(shelf.BackButton);
            check(calls.SequenceEqual(new[] { page.Items.Single(i => i.Name == samples[1].name).Id,
                "details", "output", "help", "settings", "back" }), "video and navigation controls deliver distinct events");

            var collection = new LibraryItem("series", "森林里的周末", true, 0, 8);
            var mix = new LibraryItem("extras", "幕后花絮", true, 0, 0);
            var hidden = new LibraryItem("old", "legacy.ToRrEnt", false, 22);
            var feature = new LibraryItem("movie", "去看海的夏天 (2026).mp4", false, 1L << 30);
            var byYear = new[] { new LibraryItem("latest", "新片 (2026).mkv", false, 80L << 20),
                new LibraryItem("older", "旧片 (2019).mkv", false, 3L << 30), collection, mix };
            Show(new LibraryPage("", 0, byYear.Length, byYear));
            check(shelf.FeaturedId == "latest" && shelf.Movies.Items.Count == 3 &&
                HasText(shelf.Feature, "新片 (2026)") && HasText(shelf.Movies, "旧片 (2019)"),
                "the first source movie leads even when smaller than a later release file");
            var premiere = new LibraryItem("premiere", "山海之间 第二季（2027）", true, 0, 10);
            Show(new LibraryPage("", 0, 2, new[] { premiere, byYear[0] }));
            check(shelf.FeaturedId == premiere.Id && HasText(shelf.HeroButton, "选集") &&
                HasText(shelf.Feature, premiere.Name) && HasText(shelf.Movies, "新片 (2026)"),
                "a leading dated season keeps its place ahead of a film and opens the episode list");
            var withTrailer = new[] { new LibraryItem("ad", "新片 (2026) 预告片.mp4", false, 1L << 30), byYear[0] };
            Show(new LibraryPage("", 0, withTrailer.Length, withTrailer));
            check(shelf.FeaturedId == "latest", "a trailer cannot displace the first film on the shelf");
            Show(new LibraryPage("", 32, 36, byYear));
            check(!shelf.Feature.IsVisible && shelf.Movies.Items.Count == byYear.Length,
                "later pages do not promote or drop their first movie");
            var list = new[] { collection, mix, feature, hidden, new LibraryItem("city", "山城夜色.mp4", false, 200),
                new LibraryItem("long", "从山顶到海岸线的漫长旅途，第四季最终章.mkv", false, 500) };
            Show(new LibraryPage("", 0, list.Length, list));
            foreach (var pair in new[] { ("movie", 0, 7360), ("series", 1, 52), ("city", 2, 349), ("extras", 0, 0), ("long", 1, 3540) })
                shelf.SetPreview(pair.Item1, Poster(pair.Item2), pair.Item3);
            Layout();
            check(shelf.FeaturedId == "movie" && shelf.Movies.Items.Count == 4 && !HasText(shelf, hidden.Name) &&
                shelf.PreviewFor("old") == null && shelf.SectionNote.Text == "5 项", "no metadata files appear even from an older source");
            check(HasText(Find(shelf.Movies, collection.Name), "8 集") && HasText(Find(shelf.Movies, mix.Name), "合集") &&
                shelf.PreviewFor(collection.Id) != null && shelf.PreviewFor(mix.Id) != null, "folder stills show counts instead of playback durations");
            Capture("library-cinema.png");
            Click(Find(shelf.Movies, collection.Name));
            check(calls.Last() == "series", "series card opens the original folder ID");
            Show(new LibraryPage("", 0, 2, new[] { collection, mix }));
            shelf.SetPreview("series", Poster(1), 0);
            shelf.SetPreview("extras", Poster(2), 74);
            Layout();
            check(shelf.FeaturedId == "series" && HasText(shelf.HeroButton, "选集") && HasText(shelf.Feature, "8 集") &&
                shelf.Movies.Items.Count == 1, "series feature offers episode selection without duplicating the series");
            Click(shelf.HeroButton);
            check(calls.Last() == "series", "the hero invokes its own original folder ID");
            window.Width = 766;
            window.Height = 500;
            Layout();
            check(shelf.Columns == 3 && shelf.HeroButton.IsVisible && shelf.OutputButton.IsVisible &&
                shelf.HeroButton.TranslatePoint(new Point(0, shelf.HeroButton.ActualHeight), shelf).Y < shelf.ActualHeight,
                "feature action and destination stay visible in a small window");
            Capture("library-compact.png");
            window.Width = 936;
            window.Height = 594;

            var episodes = new[]
            {
                new LibraryItem("one", "山海之间 S01E01 - 走进森林.mkv", false, 300),
                new LibraryItem("two", "山海之间 第02集 海边日出.mp4", false, 300),
                new LibraryItem("three", "山海之间.S01E03.入夜之后.mkv", false, 300),
                new LibraryItem("four", "山海之间 第 04 集 · 山路尽头.mov", false, 300),
                new LibraryItem("five", "山海之间 S01E05.mkv", false, 300)
            };
            var season = new LibraryPage("show", 0, episodes.Length, episodes);
            Show(season, "山海之间");
            check(HasText(shelf.Feature, "山海之间 S01E01 - 走进森林") &&
                HasText(Find(shelf.Movies, episodes[1].Name), "山海之间 第02集 海边日出"),
                "root and ordinary folder views never abbreviate names based on patterns alone");
            Show(season, "山海之间", episodeView: true);
            int[] scenes = { 1, 0, 2, 1, 0 };
            for (int i = 0; i < episodes.Length; i++) shelf.SetPreview(episodes[i].Id, Poster(scenes[i]), 1600 + 43 * i);
            Layout();
            var episodeButton = Find(shelf.Movies, episodes[1].Name);
            check(HasText(shelf.Feature, "第 1 集") && HasText(episodeButton, "第 2 集") &&
                HasText(Find(shelf.Movies, episodes[2].Name), "第 3 集") && HasText(Find(shelf.Movies, episodes[3].Name), "第 4 集") &&
                HasText(Find(shelf.Movies, episodes[4].Name), "第 5 集") && shelf.SectionTitle.Text == "山海之间",
                "single-season feature and cards show just the episode number, without captions or repeated show names");
            Capture("library-episodes.png");
            Click(shelf.HeroButton);
            Click(episodeButton);
            check(calls.Skip(calls.Count - 2).SequenceEqual(new[] { "one", "two" }) &&
                AutomationProperties.GetName(shelf.HeroButton) == episodes[0].Name && Equals(episodeButton.ToolTip, episodes[1].Name),
                "compact labels keep original file names, tooltips and playback IDs");
            var secondSeason = new LibraryItem("next", "山海之间 S02E01 - 归途.mp4", false, 300);
            foreach (string label in new[] { "山海之间 第二季（2026）", "山海之间 第二季 (2026)",
                "山海之间 最终季 Part 2（2026）", "山海之间 (2026)" })
            {
                Show(new LibraryPage("show", 0, 1, new[] { secondSeason }), label, true);
                check(HasText(shelf.Feature, "第 1 集") && shelf.SectionTitle.Text == label &&
                    AutomationProperties.GetName(shelf.HeroButton) == secondSeason.Name,
                    "a lone episode in a dated season keeps the compact label and original file name: " + label);
            }
            Show(new LibraryPage("show", 0, 1, new[] { secondSeason }), "山海之间特别篇 第二季（2026）", true);
            check(HasText(shelf.Feature, "山海之间 S02E01 - 归途"), "partial title matches cannot hide an unrelated episode name");
            Show(new LibraryPage("show", 0, 2, new[] { episodes[0], secondSeason }), "山海之间", true);
            check(HasText(shelf.Feature, "第 1 季 · 第 1 集") && HasText(shelf.Movies, "第 2 季 · 第 1 集"),
                "season numbers distinguish matching episodes without relying on captions");
            Show(new LibraryPage("show", 0, 33, new[] { episodes[0] }), "山海之间", true);
            check(HasText(shelf.Feature, "第 1 季 · 第 1 集"), "page one preserves the season even before seeing later pages");
            Show(new LibraryPage("show", 32, 33, new[] { secondSeason }), "山海之间", true);
            check(HasText(shelf.Movies, "第 2 季 · 第 1 集"), "later pages retain season numbers on cards");
            var uncertain = new[] { "山海之间 S01E01-E03", "山海之间 第01集 预告片", "山海之间 2026", "别的故事 S02E02" };
            var mixed = new[] { episodes[0] }.Concat(uncertain.Select((name, i) => new LibraryItem("other" + i, name + ".mp4", false, 1)))
                .Append(new LibraryItem("sub", "山海之间 第07集", true, 0)).ToArray();
            Show(new LibraryPage("show", 0, mixed.Length, mixed), "山海之间", true);
            check(uncertain.All(name => HasText(Find(shelf.Movies, name + ".mp4"), name)) &&
                HasText(shelf.Movies, "山海之间 第07集"), "ranges, extras, dates, unrelated titles and folders stay untouched");
            var otherCut = new LibraryItem("cut", "山海之间 第01集 走进森林.mp4", false, 300);
            Show(new LibraryPage("show", 0, 2, new[] { episodes[0], otherCut }), "山海之间", true);
            check(HasText(shelf.Feature, "山海之间 S01E01 - 走进森林") && HasText(shelf.Movies, "山海之间 第01集 走进森林"),
                "distinct names that would generate the same label stay distinguishable");
            var extended = new LibraryItem("extended", "山海之间 S01E01 - 加长版.mp4", false, 300);
            Show(new LibraryPage("show", 0, 3, new[] { episodes[0], extended, episodes[1] }), "山海之间", true);
            check(HasText(shelf.Feature, "第 1 集 · 走进森林") &&
                HasText(Find(shelf.Movies, extended.Name), "第 1 集 · 加长版") &&
                HasText(Find(shelf.Movies, episodes[1].Name), "第 2 集"),
                "different cuts retain distinct titles while other episodes stay compact");
            var tagged = new[] { "山海之间.S01E01.Title.1080p.WEB-DL.mkv", "山海之间.EP02.海边日出.mp4", "山海之间.1x03.入夜之后.mp4" }
                .Select((name, i) => new LibraryItem("format" + i, name, false, 300)).ToArray();
            Show(new LibraryPage("show", 0, tagged.Length, tagged), "山海之间", true);
            check(HasText(shelf.Feature, "第 1 集") && HasText(shelf.Movies, "第 2 集") && HasText(shelf.Movies, "第 3 集"),
                "episode numbers stand alone with technical tags, EP and season x episode naming");
            var numeric = new[] { "山海：远方 S02E01 - 归途", "山海：远方 S02E03 - 123", "山海：远方 S02E03-04", "山海：远方 S02E03-E04" }
                .Select((name, i) => new LibraryItem("numeric" + i, name + ".mkv", false, 300)).ToArray();
            Show(new LibraryPage("show", 0, numeric.Length, numeric), "山海：远方 第二季", true);
            check(HasText(Find(shelf.Movies, numeric[1].Name), "第 3 集"),
                "a spaced hyphen introduces a numeric episode title, not an episode range");
            check(numeric.Skip(2).All(item => HasText(Find(shelf.Movies, item.Name), Path.GetFileNameWithoutExtension(item.Name))),
                "tight numeric and E-prefixed episode ranges retain the full title");
            Show(season, "山海之间");
            check(HasText(shelf.Feature, "山海之间 S01E01 - 走进森林") &&
                HasText(Find(shelf.Movies, episodes[1].Name), "山海之间 第02集 海边日出"),
                "leaving episode view restores the original display titles on the same items");

            calls.Clear();
            shelf.ShowSources(screen, new[] { mac, local }, true);
            Layout();
            var first = Find(shelf.Sources, local.Name);
            var second = Find(shelf.Sources, mac.Name);
            check(shelf.Sources.Items.Count == 2 && shelf.SectionTitle.Text == "在客厅电视上看" &&
                first.TranslatePoint(new Point(), shelf).X < second.TranslatePoint(new Point(), shelf).X &&
                HasText(first, "本机 · 浏览本机片库") && HasText(second, "浏览共享视频") &&
                shelf.ClassicButton.IsVisible && !shelf.Movies.IsVisible && !shelf.OutputButton.IsVisible && !shelf.MoreButton.IsVisible,
                "TV source picker shows the local computer first and keeps classic file casting accessible");
            Capture("library-sources.png");
            Click(first);
            Click(second);
            Click(shelf.ClassicButton);
            check(calls.SequenceEqual(new[] { local.Key, mac.Key, "classic" }), "source picker routes device keys and classic casting");
            shelf.ShowSources(screen, new[] { local, mac }, false);
            Layout();
            check(HasText(Find(shelf.Sources, local.Name), "本机 · 选择视频文件夹"), "local videos do not require network sharing");

            shelf.ShowMessage(local, screen.Name, "请选择本机文件夹。", true);
            Layout();
            check(shelf.NoticeButton.IsVisible && shelf.Route.Text == screen.Name && !shelf.Sources.IsVisible &&
                Equals(shelf.NoticeButton.Content, "选择本机文件夹"), "empty local library offers a folder picker with a route back to the TV");
            Capture("library-empty.png");
            Click(shelf.NoticeButton);
            check(calls.Last() == "folder", "opening a local folder does not require opening sharing settings");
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
                shelf.Scroller.ScrollableHeight > 0 && shelf.Movies.Items.Count == 31 && shelf.Feature.IsVisible &&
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
