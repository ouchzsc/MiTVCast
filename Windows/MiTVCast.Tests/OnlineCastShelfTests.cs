using System.IO;
using System.Net;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace MiTVCast.Tests;

internal static class OnlineCastShelfTests
{
    internal static async Task RunAsync(string folder, Action<bool, string> check)
    {
        string directory = Directory.CreateDirectory(Path.Combine(folder, Guid.NewGuid().ToString("N"))).FullName;
        using var tv = new SocketTV();
        using var other = new SocketTV();
        var dlna = new Renderer("DLNA", "", "", IPAddress.Loopback, new Uri("http://127.0.0.1/control"), "AVTransport");
        Renderer[] receivers = { dlna };
        var window = new MainWindow(_ => Task.FromResult(receivers), Path.Combine(directory, "share.json"), "书房电脑")
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
            ShowInTaskbar = false, ShowActivated = false
        };
        var shelf = window.Channels;
        void Layout() => window.Dispatcher.Invoke(window.UpdateLayout, DispatcherPriority.Background);
        void Click(Button b) { b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Layout(); }
        Button Cast() => DeviceHomeTests.Descendants<Button>(shelf.Entries).Single(b =>
            b.IsVisible && b.Name == "CastEntry" && b.DataContext == shelf.Entries.Items[1]);
        Button TV() => window.DialogOptions.Children.OfType<Button>().Single(b =>
            b.ToolTip.ToString().Contains(tv.Target.Control.Authority));
        async Task WaitFor(Func<bool> done)
        {
            for (int i = 0; i < 180 && !done(); i++) await Task.Delay(20);
            if (!done()) throw new TimeoutException("Missing online casting UI update");
            Layout();
        }
        async Task VerifyRemote(SocketTV.Connection peer, string id, OnlineEntry entry, bool live)
        {
            Task State(string state, int elapsed = 60, int duration = 1800) =>
                peer.SendAsync(new { op = "onlineState", id, state, elapsed, duration, error = "" });
            async Task Command(Button button, string op, int? seconds = null)
            {
                await WaitFor(() => button.IsVisible && button.IsEnabled);
                Click(button);
                await ExpectCommand(op, seconds);
            }
            async Task ExpectCommand(string op, int? seconds)
            {
                var command = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(await peer.ReadAsync());
                check((string)command["op"] == op && command.Count == (seconds.HasValue ? 2 : 1) &&
                    (!seconds.HasValue || command["seconds"] is int n && n == seconds.Value),
                    $"online {(live ? "channel" : "episode")} controls send only {op} {seconds} on the initiating socket");
            }

            // Live streams must never expose seek, even if the TV reports a duration.
            await State("PLAYING", duration: live ? 1800 : 0);
            await WaitFor(() => window.OnlineToggle.IsVisible);
            check(window.OnlineStatus.Text.Contains("正在播放") && window.OnlineNow.Text.Contains(entry.Title) &&
                !window.DialogShade.IsVisible && window.PageStack.IsEnabled && shelf.Entries.IsEnabled &&
                window.OnlineToggle.IsVisible &&
                Equals(window.OnlineToggle.Content, "暂停") && window.OnlineStop.IsVisible &&
                !window.OnlineForward.IsVisible && !window.OnlineBack.IsVisible && !window.OnlineTimeline.IsVisible,
                "matching playback enables TV controls without seeking live or unknown-duration video");
            if (!live)
            {
                await State("PLAYING");
                await WaitFor(() => window.OnlineForward.IsVisible && window.OnlineBack.IsVisible);
                DeviceHomeTests.Capture((FrameworkElement)VisualTreeHelper.GetChild(window, 0),
                    Path.Combine(folder, "online-tv-remote.jpg"));
                Click(Cast());
                Click(window.DialogOptions.Children.OfType<Button>().Single(b =>
                    b.ToolTip.ToString().Contains(other.Target.Control.Authority)));
                check(window.DialogTitle.Text == "正在控制另一台电视" && window.OnlineBar.IsVisible,
                    "a different TV cannot displace an existing session");
                Click(window.Dismiss);
                Click(Cast());
                Click(TV());
                using (var reconnect = await tv.AcceptAsync(new JavaScriptSerializer().Serialize(
                    new { op = "hello", version = 1, receiverID = tv.ID, onlineCast = 1 })))
                {
                    var retry = new TVMessage(await reconnect.ReadAsync());
                    check(retry.Text("id") != id && Equals(window.OnlineDisconnect.Content, "取消等待") &&
                        !window.OnlineRemote.IsVisible && shelf.Entries.IsEnabled,
                        "the original control is parked until the replacement acknowledges loading");
                    Click(window.OnlineDisconnect);
                }
                await peer.SynchronizeAsync();
                check(window.OnlineTimeline.IsVisible && window.OnlineToggle.IsVisible,
                    "cancelling a replacement returns to the original control without stopping playback");

                var timeline = window.OnlineTimeline;
                var track = (Track)timeline.Template.FindName("PART_Track", timeline);
                check(timeline.IsVisible && track.ActualWidth > 250 && track.Maximum == 1800 && track.Value == 60,
                    "online playback shows a full-width TV timeline in seconds");
                void BeginDrag() => track.Thumb.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                void EndDrag(bool cancel = false) => track.Thumb.RaiseEvent(new DragCompletedEventArgs(0, 0, cancel)
                    { RoutedEvent = Thumb.DragCompletedEvent });
                BeginDrag();
                timeline.Value = 415;
                timeline.Value = 611;
                await State("PLAYING", 61);
                await peer.SynchronizeAsync(); // Also fails on any premature seek.
                check(timeline.Value == 611 && window.OnlinePosition.Text == "10:11" && window.OnlineDuration.Text == "30:00",
                    "TV progress cannot overwrite a local drag preview");
                EndDrag();
                await ExpectCommand("seek", 611);
                await State("PAUSED_PLAYBACK", 611);
                await WaitFor(() => Equals(window.OnlineToggle.Content, "继续") && timeline.IsEnabled);
                BeginDrag();
                timeline.Value = 123;
                await State("PAUSED_PLAYBACK", 612);
                await peer.SynchronizeAsync();
                EndDrag(cancel: true);
                check(timeline.Value == 612, "cancelling a drag restores the latest receiver position");
                timeline.Value = timeline.Maximum;
                await ExpectCommand("seek", 1799);
                await WaitFor(() => timeline.IsEnabled);
                BeginDrag();
                timeline.Value = 300;
                await State("TRANSITIONING", 0, 0);
                await WaitFor(() => !timeline.IsVisible);
                await State("PLAYING");
                await WaitFor(() => timeline.IsVisible && timeline.Value == 60);
                EndDrag();
                await peer.SynchronizeAsync(); // A stale release after buffering sends no command.
            }
            await Command(window.OnlineToggle, "pause");
            await State("PAUSED_PLAYBACK");
            await WaitFor(() => Equals(window.OnlineToggle.Content, "继续"));
            await Command(window.OnlineToggle, "play");
            await State("PLAYING");
            await WaitFor(() => Equals(window.OnlineToggle.Content, "暂停"));
            if (!live)
            {
                await Command(window.OnlineBack, "seek", 45);
                await State("PLAYING", 45);
                await peer.SynchronizeAsync();
                await Command(window.OnlineForward, "seek", 60);
                await State("PLAYING", 60);
                await peer.SynchronizeAsync();
            }
            await Command(window.OnlineStop, "stop");
            await State("STOPPED");
            await WaitFor(() => !window.OnlineRemote.IsVisible);
            check(!window.DialogShade.IsVisible && !window.OnlineBar.IsVisible && window.PageStack.IsEnabled,
                "TV stop removes the inline controls and keeps the catalog usable");
        }
        string hello = new JavaScriptSerializer().Serialize(new { op = "hello", version = 1, receiverID = tv.ID, onlineCast = 1 });
        try
        {
            const string first = "#EXTM3U\n#EXTINF:-1,山野纪行\nhttps://8.8.8.8/first.mp4\n";
            foreach (bool live in new[] { true, false })
            {
                string title = live ? "自然风光" : "海岸来信 · 第 2 集";
                string url = live ? "https://8.8.8.8/coast.m3u8" : "https://8.8.8.8/show2.mp4";
                var source = OnlineSubscription.Import("我的精选", first + $"#EXTINF:-1,{title}\n{url}\n", live);
                new OnlineSubscriptions(directory, live).Save(new[] { source });
            }
            window.Show();
            Layout();
            foreach (bool live in new[] { true, false })
            {
                Click(DeviceHomeTests.Descendants<Button>(window.DeviceList)
                    .Single(b => b.DataContext is HomeDevice d && d.Key == (live ? "live" : "vod")));
                await WaitFor(() => shelf.Reload.IsEnabled && shelf.Entries.Items.Count == 2);
                var entry = (OnlineEntry)shelf.Entries.Items[1];
                Click(Cast());
                if (live)
                {
                    check(window.DialogOptions.Children.Count == 0 && window.DialogAccept.IsVisible &&
                        window.DialogTitle.Text.Contains("未找到"), "no DLNA fallback when no MiTVCast TV is available");
                    receivers = new[] { dlna, other.Target, tv.Target };
                    Click(window.DialogAccept);
                }
                check(window.DialogShade.IsVisible && !window.PageStack.IsEnabled && window.DialogOptions.Children.Count == 3 &&
                    window.DialogCopy.Text.Contains(entry.Title) && !window.DialogCopy.Text.Contains("https:") &&
                    !window.DialogCopy.Text.Contains("我的精选"), "picker shows only explicit TVs and selected program");
                if (!live) DeviceHomeTests.Capture((FrameworkElement)VisualTreeHelper.GetChild(window, 0),
                    Path.Combine(folder, "online-tv-picker.jpg"));
                Click(TV());
                using var peer = await tv.AcceptAsync(hello);
                var load = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(await peer.ReadAsync());
                string id = (string)load["id"];
                check((bool)load["live"] == live && (string)load["url"] == entry.Url.AbsoluteUri &&
                    (string)load["title"] == entry.Title, "specific same-name receiver receives only the clicked item");
                await peer.SendAsync(new { op = "onlineState", id, state = "TRANSITIONING", elapsed = 0, duration = 0, error = "" });
                await WaitFor(() => window.OnlineStatus.Text.Contains("正在缓冲"));
                check(window.OnlineBar.IsVisible && !window.OnlineToggle.IsVisible && window.OnlineStop.IsVisible &&
                    !window.OnlineTimeline.IsVisible && !window.DialogShade.IsVisible,
                    "buffering retains stop and disconnect in the bar and disables pause or seek");
                if (live)
                {
                    Click(window.OnlineDisconnect);
                    check(!window.OnlineBar.IsVisible && shelf.Entries.IsEnabled, "disconnect returns to browsing");
                    Click(Cast());
                    await Task.Delay(60);
                    check(window.DialogTitle.Text == "选择播放电视", "cancelled transfer cannot replace a later picker");
                    Click(TV());
                    using var old = await tv.AcceptAsync();
                    await WaitFor(() => window.DialogCopy.Text.Contains("升级"));
                    check(window.DialogOptions.Children.Count == 1, "legacy TV offers explicit reselection");
                    Click(window.Dismiss);
                    Click(Cast());
                    Click(TV());
                    using var channel = await tv.AcceptAsync(hello);
                    string current = new TVMessage(await channel.ReadAsync()).Text("id")!;
                    await channel.SendAsync(new { op = "onlineState", id, state = "PLAYING", elapsed = 0, duration = 0, error = "" });
                    await channel.SynchronizeAsync();
                    check(current != id && !window.OnlineRemote.IsVisible, "old cast ID cannot enable a new remote");
                    await VerifyRemote(channel, current, entry, live);
                }
                else await VerifyRemote(peer, id, entry, live);
                check(shelf.Entries.SelectedItem == entry && !window.DialogShade.IsVisible && shelf.Browser.IsVisible,
                    "finishing a handoff keeps the current card and list");
                Click(shelf.ReturnButton);
            }
        }
        finally
        {
            window.Close();
            Directory.Delete(directory, true);
        }
    }
}
