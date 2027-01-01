using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MiTVCast.Tests;

internal static class StartupIntroTests
{
    internal static async Task RunAsync(string folder, Action<bool, string> check)
    {
        string[] none = Array.Empty<string>();
        check(StartupIntro.Eligible(none, true, false, false) &&
            new[] { "--background", "--setup-peers", "--updated", "--rollback", "file.mp4" }
                .All(arg => !StartupIntro.Eligible(new[] { arg }, true, false, false)),
            "Only an ordinary foreground cold launch prepares the intro");
        check(!StartupIntro.Eligible(none, false, false, false) && !StartupIntro.Eligible(none, true, true, false) &&
            !StartupIntro.Eligible(none, true, false, true), "Reduced motion, high contrast and remote sessions skip the intro");
        using (var wave = StartupIntro.OpenSound() ?? throw new IOException("Missing startup wave"))
        using (var reader = new BinaryReader(wave))
        {
            bool pcm = reader.ReadUInt32() == 0x46464952 && wave.Length == 44 + 52800 * 2;
            wave.Position = 20;
            check(pcm && reader.ReadUInt16() == 1 && reader.ReadUInt16() == 1 && reader.ReadInt32() == 24000,
                "Both build variants embed 2.2 seconds of mono PCM without external audio files");
        }
        using (var icon = Application.GetResourceStream(new Uri("/MiTVCast;component/MiTVCast.ico", UriKind.Relative)).Stream)
        {
            var frames = new IconBitmapDecoder(icon, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames;
            check(new[] { 16, 24, 32, 48, 128, 256 }.All(size => frames.Any(f => f.PixelWidth == size && f.PixelHeight == size)),
                "The embedded app icon includes taskbar, desktop and high-DPI sizes");
        }

        var search = new TaskCompletionSource<Renderer[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        MainWindow Window() => new MainWindow(_ => { calls++; return search.Task; },
            Path.Combine(folder, "intro-" + Guid.NewGuid().ToString("N") + ".json"))
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
            ShowInTaskbar = false, ShowActivated = false
        };
        var window = Window();
        void Layout() => window.Dispatcher.Invoke(window.UpdateLayout, DispatcherPriority.Background);
        try
        {
            var intro = window.Intro;
            intro.Prepare();
            window.Show();
            window.RenderDevices(Array.Empty<PeerDevice>(), "书房电脑");
            Layout();
            check(calls == 1 && intro.IsVisible && !window.PageStack.IsEnabled && window.FirstSearch.IsVisible &&
                !window.SingleDevice.IsVisible && window.HomePage.IsVisible && !window.Shelf.IsVisible,
                "Cold launch covers the first frame and starts discovery without exposing an empty or local shelf");
            int Draw(double seconds, string name)
            {
                intro.Advance(seconds);
                Layout();
                var visual = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
                var frame = new RenderTargetBitmap((int)visual.ActualWidth, (int)visual.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                frame.Render(visual);
                using var stream = File.Create(Path.Combine(folder, "intro-" + name + ".png"));
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(frame));
                encoder.Save(stream);
                var pixels = new byte[frame.PixelWidth * frame.PixelHeight * 4];
                frame.CopyPixels(pixels, frame.PixelWidth * 4, 0);
                int red = 0;
                for (int i = 0; i < pixels.Length; i += 4)
                    if (pixels[i + 2] > 120 && pixels[i + 2] > pixels[i + 1] * 1.6) red++;
                return red;
            }
            int initial = Draw(0, "0"), left = Draw(.19, "1"), folds = Draw(.50, "2"), full = Draw(.75, "3");
            check(initial == 0 && left > 0 && folds > left && full > folds && full > 6000,
                "Rendered logo grows from a solid background through the folds to the impact frame");
            int fading = Draw(1.65, "4");
            int revealed = Draw(2.025, "5");
            check(fading > 0 && revealed < left && Math.Abs(intro.Opacity - .5) < .01,
                "The mark fades before the device page is revealed over the final 700 ms");
            intro.Advance(2.2);
            Layout();
            check(!intro.IsVisible && window.PageStack.IsEnabled && window.FirstSearch.IsVisible && !window.SingleDevice.IsVisible,
                "Slow discovery does not stall launch or flash the local-only state");
            intro.Prepare();
            window.Hide();
            window.Show();
            Layout();
            check(!intro.IsVisible, "Restoring the same window cannot replay the intro");
            search.SetResult(Array.Empty<Renderer>());
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Layout();
            check(!window.FirstSearch.IsVisible && window.SingleDevice.IsVisible,
                "A completed empty search preserves the original retry and help actions");
        }
        finally { window.Close(); }

        foreach (var mode in new[] { "background", "keyboard", "mouse", "hide" })
        {
            var sample = Window();
            try
            {
                sample.Intro.Prepare();
                sample.Show();
                Layout();
                sample.Intro.Begin(mode != "background", sound: false);
                if (mode == "keyboard")
                {
                    var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(sample), 0, Key.Escape)
                        { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                    sample.RaiseEvent(key);
                    check(key.Handled, "A skip key is consumed before the underlying shortcuts");
                }
                if (mode == "mouse") sample.Intro.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = Mouse.PreviewMouseDownEvent });
                if (mode == "hide") { sample.Hide(); sample.Show(); }
                Layout();
                check(!sample.Intro.IsVisible && sample.PageStack.IsEnabled && sample.HomePage.IsVisible,
                    "Intro completes cleanly without replay or navigation on " + mode);
            }
            finally { sample.Close(); }
        }
    }
}
