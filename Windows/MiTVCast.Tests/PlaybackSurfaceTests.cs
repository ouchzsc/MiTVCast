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
    // Give the packaged silent pattern two text cues separated by a gap. The MKV's
    // extra audio track is synthetic silence, matching a source that needs AAC conversion.
    private static (string mp4, string mkv, string fallback) CaptionSamples(string sample)
    {
        string prefix = Path.Combine(Path.GetTempPath(), "MiTVCast-Captions-" + Guid.NewGuid().ToString("N"));
        string srt = prefix + ".srt", mp4 = prefix + ".mp4", mkv = prefix + ".mkv", fallback = prefix + "-ffv1.mkv";
        try
        {
            File.WriteAllText(srt, "1\n00:00:00,100 --> 00:00:01,700\n第一句\n\n" +
                "2\n00:00:02,500 --> 00:00:04,900\n第二句\n\n");
            string settings = "-t 5 -c:v copy -metadata:s:s:0 language=chi -disposition:s:0 default ";
            var start = new ProcessStartInfo(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe"),
                $"-nostdin -n -v error -i \"{sample}\" -f srt -i \"{srt}\" -f lavfi -i anullsrc=r=48000:cl=stereo " +
                $"-map 0:v -map 1:s {settings}-c:s mov_text -movflags +faststart \"{mp4}\" " +
                $"-map 0:v -map 2:a -map 1:s {settings}-c:a eac3 -c:s srt \"{mkv}\" " +
                $"-map 0:v -map 1:s -t 5 -vf scale=320:180 -c:v ffv1 -c:s srt \"{fallback}\"")
                { UseShellExecute = false, CreateNoWindow = true };
            using var process = Process.Start(start) ?? throw new IOException("Failed to start the caption fixture.");
            if (!process.WaitForExit(15000)) { process.Kill(); throw new TimeoutException(); }
            if (process.ExitCode != 0) throw new IOException("Failed to create caption fixtures.");
            return (mp4, mkv, fallback);
        }
        catch
        {
            CompatibilityVideo.Remove(mp4);
            CompatibilityVideo.Remove(mkv);
            CompatibilityVideo.Remove(fallback);
            throw;
        }
        finally { File.Delete(srt); }
    }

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
            check(!surface.SubtitleButton.IsVisible && !surface.SubtitlePanel.IsVisible,
                $"The silent {kind} fixture has no phantom subtitle controls");
            return true;
        }

        async Task CheckCaptions(Uri source, bool mkv)
        {
            string kind = (source.IsFile ? "local" : "loopback HTTP") + (mkv ? " MKV" : " MP4");
            error = null;
            surface.PlayLocal(source, "字幕样片", "测试电脑");
            await Until(() => error != null || surface.ConvertButton.IsVisible ||
                surface.Timeline.IsEnabled && surface.SubtitleButton.IsVisible);
            check(error == null && surface.Timeline.IsEnabled && surface.SubtitleButton.IsVisible &&
                surface.VideoHost.Children[0] is MediaElement { HasVideo: true } media &&
                (mkv ? media.Source.IsFile && media.Source.LocalPath.EndsWith(".mp4") && media.HasAudio
                     : media.Source == source), $"WPF opens {kind} with its embedded subtitles");
            string? output = mkv ? ((MediaElement)surface.VideoHost.Children[0]).Source.LocalPath : null;
            check(await Until(() => surface.SubtitleText.Text == "第一句" && surface.SubtitlePanel.IsVisible),
                $"The {kind} decoder clock displays the first cue automatically");
            Click(surface.ToggleButton);
            surface.Timeline.Value = 3;
            surface.UpdateLayout();
            check(surface.SubtitleText.Text == "第二句" && surface.SubtitlePanel.ActualHeight > 0 &&
                surface.SubtitlePanel.TranslatePoint(new Point(0, surface.SubtitlePanel.ActualHeight), surface).Y <=
                surface.MovieTitle.TranslatePoint(new Point(), surface).Y,
                $"Paused {kind} seek changes the displayed cue above the title");
            Click(surface.SubtitleButton);
            check(!surface.SubtitlePanel.IsVisible && surface.SubtitleText.Text == "" &&
                AutomationProperties.GetName(surface.SubtitleButton) == "开启字幕", $"Hide the {kind} subtitle");
            Click(surface.SubtitleButton);
            check(surface.SubtitleText.Text == "第二句", $"Restore the current {kind} cue while paused");
            surface.Timeline.Value = 2;
            check(!surface.SubtitlePanel.IsVisible, $"Seeking backward into a {kind} gap clears the cue");
            if (mkv && source.IsFile)
            {
                surface.Timeline.Value = 4;
                Click(surface.ToggleButton);
                check(await Until(() => AutomationProperties.GetName(surface.ToggleButton) == "重新播放") &&
                    !surface.SubtitlePanel.IsVisible, "End clears the subtitle");
                Click(surface.ToggleButton);
                check(await Until(() => surface.SubtitleText.Text == "第一句"), "Replay restarts subtitles");
            }
            Click(surface.ReturnButton);
            check(!surface.SubtitleButton.IsVisible && !surface.SubtitlePanel.IsVisible &&
                surface.SubtitleText.Text == "" && (output == null || await Until(() => !File.Exists(output))),
                $"Leaving {kind} clears subtitle controls, text and any temporary file");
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

            var samples = CaptionSamples(path);
            try
            {
                foreach (var file in new[] { samples.mp4, samples.mkv })
                {
                    await CheckCaptions(new Uri(file), file == samples.mkv);
                    using var host = new VideoServer(file, renderer);
                    await CheckCaptions(host.Url, file == samples.mkv);
                }
                // No fast remux for FFV1. Stock Windows offers manual conversion, but a
                // system with an optional decoder may instead play this source directly.
                error = null;
                surface.PlayLocal(new Uri(samples.fallback), "兼容播放样片", "测试电脑");
                await Until(() => surface.ConvertButton.IsVisible || surface.Timeline.IsEnabled || error != null, 27000);
                if (surface.ConvertButton.IsVisible) Click(surface.ConvertButton);
                check(await Until(() => surface.Timeline.IsEnabled && surface.SubtitleButton.IsVisible &&
                    surface.SubtitleText.Text == "第一句"), "Fallback playback preserves embedded text on FFV1");
                Click(surface.ReturnButton);

                surface.PlayLocal(new Uri(samples.mkv), "立即切换", "测试电脑");
                surface.ShowRemote("另一部影片", "测试电脑", "电视", null);
                await Task.Delay(400);
                check(surface.MovieTitle.Text == "另一部影片" && surface.VideoHost.Children.Count == 0 &&
                    !surface.SubtitleButton.IsVisible && !surface.SubtitlePanel.IsVisible && surface.Status.Text == "",
                    "A replaced MKV cannot reopen the player, show captions or overwrite the new session");
            }
            finally
            {
                surface.Reset();
                CompatibilityVideo.Remove(samples.mp4);
                CompatibilityVideo.Remove(samples.mkv);
                CompatibilityVideo.Remove(samples.fallback);
            }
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
