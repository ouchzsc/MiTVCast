using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace MiTVCast.Tests;

internal static class InlinePlaybackTests
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        using var media = new OnlinePlayerTests.Media();
        var player = new OnlinePlayer(media.Url("slides.mp4"), "测试影片", false, "片单");
        var window = new Window
        {
            Content = player, ShowActivated = false, ShowInTaskbar = false, Width = 900, Height = 580,
            Left = -20000, Top = -20000, WindowStartupLocation = WindowStartupLocation.Manual
        };
        var positions = new List<int>();
        player.Progress += (elapsed, _) => positions.Add(elapsed);
        static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static async Task Wait(Func<bool> done)
        {
            for (int i = 0; i < 200 && !done(); i++) await Task.Delay(40);
            if (!done()) throw new TimeoutException("Online player did not reach expected state");
        }
        try
        {
            window.Show();
            await Wait(() => player.Timeline.IsEnabled);
            Click(player.ToggleButton);
            check(player.Timeline.Maximum == 12 && player.DurationLabel.Text == "00:12" &&
                AutomationProperties.GetName(player.ToggleButton) == "播放", "On-demand uses the library's controls");
            player.Timeline.Value = 10;
            await Wait(() => positions.LastOrDefault() == 10);
            await Task.Delay(300);
            check(player.Elapsed.Text == "00:10" && player.Timeline.Value == 10 &&
                AutomationProperties.GetName(player.ToggleButton) == "播放" && player.VideoHost.Children.Count == 1,
                "A paused seek displays and saves the confirmed frame without resuming");
            player.Timeline.Value = 4;
            Click(player.ReturnButton);
            check(player.VideoHost.Children.Count == 0 && positions.Last() == 10,
                "Leaving during a seek keeps the last confirmed position and releases the decoder");
        }
        finally { window.Close(); }
    }
}
