using System.Diagnostics;
using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace MiTVCast.Tests;

internal static class PlaybackSurfaceTests
{
    // Run only with the packaged silent, five-second H.264 test pattern.
    internal static async Task RunSampleAsync(string folder, Action<bool, string> check)
    {
        string path = Path.GetFullPath(Path.Combine(folder, "sample.mp4"));
        if (!File.Exists(path)) throw new FileNotFoundException("The silent playback fixture is missing.");
        var surface = new PlaybackSurface { Focusable = false };
        var window = new Window
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
            Width = 800, Height = 480, ShowActivated = false, ShowInTaskbar = false, Opacity = 0,
            Content = surface
        };
        window.PreviewGotKeyboardFocus += (_, e) => e.Handled = true;
        int backs = 0, commands = 0;
        string? error = null;
        surface.Back += () => backs++;
        surface.Failed += message => error = message;
        surface.StopRequested += () => commands++;
        surface.ToggleRequested += () => commands++;
        surface.SeekRequested += _ => commands++;
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static async Task<bool> Until(Func<bool> condition, int milliseconds = 8000)
        {
            var clock = Stopwatch.StartNew();
            while (!condition() && clock.ElapsedMilliseconds < milliseconds) await Task.Delay(50);
            return condition();
        }

        async Task<bool> Play(Uri source, string kind)
        {
            error = null;
            surface.PlayLocal(source, "测试视频", "测试电脑");
            await Until(() => surface.Timeline.IsEnabled || error != null || surface.ConvertButton.IsVisible, 27000);
            if (!surface.Timeline.IsEnabled)
            {
                // Distinguish a missing Windows decoder from a regression in PlaybackSurface.
                MediaPlayer? probe = null;
                bool? playable = null;
                try
                {
                    probe = new MediaPlayer { IsMuted = true };
                    probe.MediaOpened += (_, _) => playable = probe.HasVideo;
                    probe.MediaFailed += (_, _) => playable = false;
                    probe.Open(source);
                    probe.Play();
                    await Until(() => playable.HasValue);
                }
                catch (Exception ex) when (ex is NotSupportedException or DllNotFoundException or
                    System.Runtime.InteropServices.COMException) { playable = false; }
                finally { probe?.Close(); }
                if (playable == false)
                {
                    Console.WriteLine($"SKIP: Windows MediaPlayer cannot decode the silent {kind} sample.");
                    surface.Reset();
                    return false;
                }
            }
            check(error == null && surface.Timeline.IsEnabled && surface.Timeline.Maximum == 5 &&
                surface.DurationLabel.Text == "00:05" && surface.VideoHost.Children.Count == 1 &&
                surface.VideoHost.Children[0] is MediaElement { HasVideo: true, HasAudio: false },
                $"WPF decodes the five-second silent {kind} sample");
            var player = (MediaElement)surface.VideoHost.Children[0];
            check(await Until(() => surface.Timeline.Value >= 1 && player.Position.TotalSeconds >= 0.9),
                $"The real {kind} decoder clock advances the timeline");
            return true;
        }

        try
        {
            window.Show();
            var missing = $"missing-{Guid.NewGuid():N}.avi";
            surface.PlayLocal(new Uri(Path.Combine(Path.GetDirectoryName(path)!, missing)), "缺失的视频", "测试电脑");
            check(await Until(() => error != null, 27000) && !error!.Contains(missing) &&
                surface.VideoHost.Children.Count == 0 && !surface.ToggleButton.IsEnabled && !surface.Timeline.IsEnabled,
                "A missing local video releases its decoder and reports a sanitized failure");

            if (!await Play(new Uri(path), "local file")) return;
            Click(surface.ToggleButton);
            var player = (MediaElement)surface.VideoHost.Children[0];
            surface.Timeline.Value = 3;
            bool reached = await Until(() => Math.Abs(player.Position.TotalSeconds - 3) < 0.4);
            var pausedAt = player.Position;
            await Task.Delay(350);
            check(reached && Math.Abs((player.Position - pausedAt).TotalSeconds) < 0.2 &&
                AutomationProperties.GetName(surface.ToggleButton) == "播放" && surface.Elapsed.Text == "00:03",
                "The local slider seeks the paused decoder");
            Click(surface.ToggleButton);
            check(await Until(() => AutomationProperties.GetName(surface.ToggleButton) == "重新播放") &&
                surface.Timeline.Value == 5, "Resuming reaches the real end of the movie");
            Click(surface.ToggleButton);
            check(await Until(() => surface.Timeline.Value is >= 1 and < 5 && player.Position.TotalSeconds < 5),
                "Replay restarts the local decoder");
            Click(surface.ReturnButton);
            check(backs == 1 && commands == 0 && surface.VideoHost.Children.Count == 0 && !surface.Timeline.IsEnabled,
                "Back closes local playback without sending TV commands");

            var renderer = new Renderer("Test", "", "", IPAddress.Loopback, new Uri("http://127.0.0.1/"), "Test");
            using var server = new VideoServer(path, renderer);
            if (!await Play(server.Url, "loopback HTTP")) return;
            Click(surface.EndButton);
            check(server.Bytes > 0 && backs == 2 && commands == 0 && surface.VideoHost.Children.Count == 0 &&
                !surface.EndButton.IsEnabled, "End closes a real loopback stream without issuing a remote stop");
        }
        finally
        {
            surface.Reset();
            window.Close();
        }
    }

    internal static void Run(Action<bool, string> check)
    {
        var surface = new PlaybackSurface();
        var cover = new DrawingImage(new GeometryDrawing(Brushes.SteelBlue, null,
            new RectangleGeometry(new Rect(0, 0, 160, 90))));
        int back = 0, toggle = 0, stop = 0;
        var seeks = new List<int>();
        var errors = new List<string>();
        surface.Back += () => back++;
        surface.ToggleRequested += () => toggle++;
        surface.StopRequested += () => stop++;
        surface.SeekRequested += seeks.Add;
        surface.Failed += errors.Add;
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        surface.ShowRemote("去看海的夏天", "随身 MacBook", "客厅电视", cover);
        surface.UpdateRemote(273, 768, false, true);
        surface.Measure(new Size(956, 612));
        surface.Arrange(new Rect(0, 0, 956, 612));
        surface.UpdateLayout();
        check(surface.MovieTitle.Text == "去看海的夏天" && surface.Origin.Text == "来自 随身 MacBook" &&
            surface.Destination.Text == "在客厅电视上播放" && surface.Cover.Source == cover &&
            surface.VideoHost.Children.Count == 0, "TV controls show title and artwork without opening a local video");
        check(surface.Elapsed.Text == "04:33" && surface.DurationLabel.Text == "12:48" &&
            surface.Timeline.Template.FindName("PART_Track", surface.Timeline) is Track track &&
            track.Maximum == 768 && track.Value == 273 && track.ActualWidth > 250 && seeks.Count == 0,
            "Playback position renders on the actual slider without sending a seek");
        Click(surface.ToggleButton);
        check(toggle == 1 && AutomationProperties.GetName(surface.ToggleButton) == "暂停",
            "Remote toggle waits for the receiver to confirm pause");
        surface.UpdateRemote(3611, 7200, true, true);
        check(AutomationProperties.GetName(surface.ToggleButton) == "播放" &&
            surface.Elapsed.Text == "1:00:11" && surface.DurationLabel.Text == "2:00:00",
            "The paused state and hour-long timelines follow the receiver");
        surface.Timeline.Value = 401;
        surface.Timeline.Value = surface.Timeline.Maximum;
        check(seeks.SequenceEqual(new[] { 401, 7199 }), "Seek requests are in seconds and stop before EOF");
        surface.UpdateRemote(999, 90, true, false);
        check(!surface.ToggleButton.IsEnabled && !surface.EndButton.IsEnabled && !surface.Timeline.IsEnabled &&
            surface.Timeline.Value == 90 && seeks.Count == 2, "Busy receiver disables controls and trims stale time safely");
        surface.UpdateRemote(-1, -1, false, true);
        check(surface.Elapsed.Text == "00:00" && surface.DurationLabel.Text == "--:--" &&
            !surface.Timeline.IsEnabled && surface.EndButton.IsEnabled, "Unknown duration disables only seeking");
        Click(surface.EndButton);
        check(stop == 1 && back == 0, "TV stop is a separate command from returning to the library");
        Click(surface.ReturnButton);
        surface.UpdateRemote(1, 42, false, true);
        check(back == 1 && stop == 1 && surface.Cover.Source == cover && surface.Timeline.Value == 1,
            "Back leaves TV playback available for returning to its controls");
        surface.Reset();
        surface.UpdateRemote(1, 42, false, true);
        check(surface.Cover.Source == null && !surface.ToggleButton.IsEnabled &&
            !surface.Timeline.IsEnabled && seeks.Count == 2, "Ending the session drops artwork and ignores late TV updates");

        surface.ShowRemote("没有封面", "本机", "卧室电视", null);
        check(surface.NoCover.Visibility == Visibility.Visible && !surface.EndButton.IsEnabled,
            "An unconfirmed cast replaces the previous artwork and cannot control an earlier session");
        surface.PlayLocal(new Uri("ftp://example.invalid/private.mkv"), "不可用", "本机");
        check(errors.Count == 1 && !errors[0].Contains("private") && surface.VideoHost.Children.Count == 0 &&
            surface.NoCover.Visibility == Visibility.Collapsed, "Invalid playback sources fail before opening any decoder");
        surface.Reset();
        surface.Reset();
        check(surface.Status.Visibility == Visibility.Collapsed && surface.MovieTitle.Text == "" &&
            surface.ConvertButton.Visibility == Visibility.Collapsed, "Reset is idempotent and clears failure state");

        var shared = new Uri("http://127.0.0.1:61000/private-name/movie.MKV?ticket=sample");
        var local = new Uri("file:///C:/Samples/Family%202027.mp4");
        check(CompatibilityVideo.ValidSource(shared) && CompatibilityVideo.ValidSource(local) &&
            !CompatibilityVideo.ValidSource(new Uri("relative.mp4", UriKind.Relative)) &&
            !CompatibilityVideo.ValidSource(new Uri("file://example.invalid/share/movie.mp4")) &&
            !CompatibilityVideo.ValidSource(new Uri("file:///")) &&
            !CompatibilityVideo.ValidSource(new Uri("http://127.0.0.1/playlist.m3u8")),
            "Only absolute local or controller-supplied HTTP video sources are accepted");
        string pipe = CompatibilityVideo.Arguments(shared, "out.mp4");
        string file = CompatibilityVideo.Arguments(local, "out.mp4");
        check(pipe.Contains("-protocol_whitelist pipe -f matroska") && pipe.Contains("-i pipe:0") &&
            !pipe.Contains("127.0.0.1") && !pipe.Contains("private-name") && !pipe.Contains("ticket") &&
            file.Contains("-protocol_whitelist file -f mov -enable_drefs 0 -use_absolute_path 0") &&
            file.Contains("-fs 2000000000") && file.Contains("-c:v libx264") && file.Contains("-c:a aac"),
            "Compatibility conversion bounds output, forces the demuxer and keeps private HTTP URLs out of FFmpeg");
    }
}
