using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace MiTVCast;

public partial class MainWindow
{
    private Action? onlineSearchDone;
    private OnlineSession? connecting, controlling;
    private OnlineCast? onlineSeek;
    private bool renderingOnlinePosition;
    private OnlineCast? ActiveOnline => connecting == null ? controlling?.Remote : null;

    // Keep the previous control socket until the TV acknowledges its replacement.
    private sealed class OnlineSession
    {
        internal readonly Renderer TV;
        internal readonly string Title;
        internal readonly CancellationTokenSource Request;
        internal OnlineCast? Remote;
        internal bool Sending;

        internal OnlineSession(Renderer tv, string title, CancellationTokenSource request) =>
            (TV, Title, Request) = (tv, title, request);
    }

    private bool OnlineAllowed()
    {
        if (peers?.Enabled == false)
            Notice("局域网互联已关闭", "请先在本机设置中开启局域网互联。");
        else if (playback != null)
            Notice("正在投屏", "请先结束这台电脑上的片库投屏，再投放在线节目。");
        else if (connecting != null || controlling?.Sending == true)
            Notice("正在连接或发送指令", "请稍后重试，或先取消等待。");
        else return true;
        return false;
    }

    // The picker never changes the preferred TV, starts a file server or
    // selects a fallback renderer. Browsing remains available during playback.
    private void ChooseOnlineTV(OnlineEntry entry, bool live)
    {
        if (!Channels.CanCast(entry) || lifetime.IsCancellationRequested || !OnlineAllowed()) return;
        var receivers = devices.Where(d => d.IsReceiver).ToArray();
        if (receivers.Length == 0 && searching) { Search(); return; }
        if (receivers.Length == 0)
            OpenDialog("未找到 MiTVCast 电视", "请在同一局域网的电视上打开 MiTVCast TV 1.21 或更高版本。", "重新搜索", Search);
        else
        {
            OpenDialog("选择播放电视", $"《{entry.PlaybackTitle}》\n只向所选电视发送节目的名称和播放地址。电视会自行联网播放，替换当前内容。请在可信局域网内使用。", null, null);
            foreach (var tv in receivers) AddOnlineTarget(tv, () => SendOnline(entry, live, tv));
            AddOption("重新搜索", Search);
        }

        void Search()
        {
            if (!OnlineAllowed()) return;
            Notice("正在搜索电视…", "请在电视上打开 MiTVCast。");
            onlineSearchDone = () =>
            {
                CloseDialog();
                ChooseOnlineTV(entry, live);
            };
            if (!searching) _ = RefreshAsync();
        }
    }

    private void AddOnlineTarget(Renderer tv, Action send)
    {
        var name = TVMessage.Clean(tv.Name, "MiTVCast TV", 32);
        string label = name + " · " + tv.Control.Authority;
        var panel = new DockPanel { Width = 310, Height = 45 };
        panel.Children.Add(new TextBlock { FontFamily = new FontFamily("Segoe MDL2 Assets"), Text = "\uE7F4",
            FontSize = 20, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
        var play = new TextBlock { Text = "▶  在此播放", VerticalAlignment = VerticalAlignment.Center,
            FontSize = 13, Margin = new Thickness(12, 0, 0, 0) };
        DockPanel.SetDock(play, Dock.Right);
        panel.Children.Add(play);
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock { Text = name, FontSize = 15, FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis });
        labels.Children.Add(new TextBlock { Text = tv.Control.Authority, Foreground = (Brush)FindResource("Muted"), FontSize = 12 });
        panel.Children.Add(labels);
        var button = new Button { Content = panel, ToolTip = label, Margin = new Thickness(0, 0, 0, 7) };
        System.Windows.Automation.AutomationProperties.SetName(button, "在此播放 · " + label);
        button.Click += (_, _) => { CloseDialog(); send(); };
        DialogOptions.Children.Add(button);
    }

    private void CancelOnlineDialog() => onlineSearchDone = null;

    private void DisconnectOnline()
    {
        var previous = controlling;
        var opening = connecting;
        controlling = connecting = null;
        previous?.Request.Cancel();
        opening?.Request.Cancel();
        RenderOnlineBar();
    }

    private void DetachOnline(object sender, RoutedEventArgs e)
    {
        if (connecting is not { } opening) { DisconnectOnline(); return; }
        connecting = null;
        opening.Request.Cancel();
        RenderOnlineBar();
    }

    private void RenderOnlineBar()
    {
        var session = connecting ?? controlling;
        var remote = ActiveOnline;
        if (onlineSeek != remote || remote?.CanSeek != true) onlineSeek = null;
        OnlineBar.Visibility = Show(session != null && Channels.Player == null);
        OnlineRemote.Visibility = Show(remote != null);
        OnlineProgress.Visibility = Show(remote?.CanSeek == true);
        if (session == null) return;
        OnlineNow.Text = session.Title;
        string state = remote?.State switch
        {
            "PLAYING" => "正在播放", "PAUSED_PLAYBACK" => "已暂停",
            "TRANSITIONING" => "正在缓冲", _ => "正在连接"
        };
        OnlineStatus.Text = state + " · " + TVMessage.Clean(session.TV.Name, "MiTVCast TV", 32);
        OnlineDisconnect.Content = remote == null ? "取消等待" : "断开控制";
        OnlineDisconnect.ToolTip = "断开后电视将继续播放";
        OnlineProgress.IsEnabled = OnlineRemote.IsEnabled = !session.Sending;
        if (remote == null) return;
        OnlineToggle.Visibility = Show(remote.State is "PLAYING" or "PAUSED_PLAYBACK");
        OnlineToggle.Content = remote.State == "PAUSED_PLAYBACK" ? "继续" : "暂停";
        if (!remote.CanSeek || onlineSeek != null) return;
        renderingOnlinePosition = true;
        OnlineTimeline.Maximum = remote.Duration;
        OnlineTimeline.Value = remote.Elapsed;
        renderingOnlinePosition = false;
        OnlineDuration.Text = Clock(remote.Duration);
        OnlinePosition.Text = Clock((int)OnlineTimeline.Value);
    }

    private void StartOnlineSeek(object sender, DragStartedEventArgs e)
    {
        if (ActiveOnline is { CanSeek: true } remote && OnlineProgress.IsEnabled) onlineSeek = remote;
    }

    private void OnlinePositionChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (renderingOnlinePosition || ActiveOnline is not { CanSeek: true } || !OnlineProgress.IsEnabled) return;
        OnlinePosition.Text = Clock((int)e.NewValue);
        if (onlineSeek == null) ControlOnline(sender, e);
    }

    private void EndOnlineSeek(object sender, DragCompletedEventArgs e)
    {
        if (onlineSeek is not { } remote || ActiveOnline != remote) return;
        onlineSeek = null;
        if (e.Canceled || !remote.CanSeek) RenderOnlineBar();
        else ControlOnline(sender, e);
    }

    private async void ControlOnline(object sender, RoutedEventArgs e)
    {
        if (controlling is not { Sending: false } current || ActiveOnline is not { } remote) return;
        current.Sending = true;
        OnlineRemote.IsEnabled = OnlineProgress.IsEnabled = false;
        try
        {
            if (sender == OnlineStop) await remote.StopAsync();
            else if (sender == OnlineToggle && remote.State is "PLAYING" or "PAUSED_PLAYBACK") await remote.ToggleAsync();
            else if (sender == OnlineForward) await remote.SkipAsync(15);
            else if (sender == OnlineBack) await remote.SkipAsync(-15);
            else if (sender == OnlineTimeline) await remote.SeekAsync((int)OnlineTimeline.Value);
        }
        catch (Exception)
        {
            if (controlling == current)
            {
                DisconnectOnline();
                if (Channels.IsVisible && Channels.Player == null && !OverlayVisible) Notice("电视控制已断开", "可用电视遥控器继续操作。");
            }
        }
        finally
        {
            current.Sending = false;
            if (controlling == current) OnlineRemote.IsEnabled = OnlineProgress.IsEnabled = true;
        }
    }

    private async void SendOnline(OnlineEntry entry, bool live, Renderer tv)
    {
        if (lifetime.IsCancellationRequested || !Channels.CanCast(entry) || !OnlineAllowed()) return;
        if (!devices.Any(d => d.IsReceiver && d.Control == tv.Control && d.LocalIP.Equals(tv.LocalIP) &&
            d.Name == tv.Name && string.Equals(d.ReceiverID, tv.ReceiverID, StringComparison.OrdinalIgnoreCase)))
        {
            Notice("电视已离线或更换", "请重新选择电视。");
            return;
        }
        if (controlling is { TV: var active } && (active.Control != tv.Control ||
            !string.Equals(active.ReceiverID, tv.ReceiverID, StringComparison.OrdinalIgnoreCase)))
        {
            Notice("正在控制另一台电视", "请先停止播放或断开控制，再切换到另一台电视。");
            return;
        }
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var session = new OnlineSession(tv, entry.PlaybackTitle, request);
        connecting = session;
        RenderOnlineBar();
        try
        {
            if (tv.ReceiverID == null)
            {
                using var probe = new ReceiverSocket(false);
                await probe.ConnectAsync(tv, request.Token);
                if (request.IsCancellationRequested) return;
                if (!probe.SupportsOnlineCast || probe.ReceiverID == null)
                    throw new IOException("请升级电视端 MiTVCast 至 1.21 或更高版本。");
                tv = tv.WithID(probe.ReceiverID);
            }
            await OnlineCast.SendAsync(tv, entry, live, remote =>
            {
                if (connecting == session)
                {
                    var previous = controlling;
                    controlling = session;
                    connecting = null;
                    previous?.Request.Cancel();
                }
                if (controlling != session) return;
                session.Remote = remote;
                RenderOnlineBar();
            }, request.Token);
        }
        catch (Exception error)
        {
            if (request.IsCancellationRequested || !Channels.IsVisible || OverlayVisible ||
                !Channels.PageContent.IsEnabled || (connecting != session && controlling != session)) return;
            Notice(session.Remote == null ? "未能确认电视播放" : "电视控制已断开",
                error is IOException ? error.Message : "请检查电视和网络，或点节目名称在本机播放。");
            if (Channels.CanCast(entry)) AddOption("重新选择电视", () => ChooseOnlineTV(entry, live));
        }
        finally
        {
            if (connecting == session) connecting = null;
            if (controlling == session) controlling = null;
            RenderOnlineBar();
        }
    }
}
