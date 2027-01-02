using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;

namespace MiTVCast;

public partial class MainWindow
{
    private Action? onlineSearchDone;
    private CancellationTokenSource? onlineRequest;
    private OnlineCast? onlineRemote;
    private OnlineCast? onlineSeek;
    private bool renderingOnlinePosition;

    // The picker is separate from the classic player. It never changes the
    // preferred TV, starts a file server or selects a fallback renderer.
    private void ChooseOnlineTV(OnlineEntry entry, bool live)
    {
        if (!Channels.CanCast(entry) || lifetime.IsCancellationRequested) return;
        var receivers = devices.Where(d => d.IsReceiver).ToArray();
        if (receivers.Length == 0 && searching)
        {
            Search();
            return;
        }
        if (receivers.Length == 0)
            OpenDialog("未找到 MiTVCast 电视", "请在同一局域网的电视上打开 MiTVCast，再重新搜索。电视自带的 DLNA 不支持在线节目。", "重新搜索", Search);
        else
        {
            OpenDialog("选择电视播放", $"《{entry.Title}》\n只把这个节目的名称和播放地址发送给所选电视。电视会直接联网播放，替换当前内容。", null, null);
            foreach (var tv in receivers)
            {
                var name = TVMessage.Clean(tv.Name, "MiTVCast TV", 20);
                AddOption($"{name}   ·   {tv.Control.Authority}", () => SendOnline(entry, live, tv));
            }
            if (playback == null) AddOption("重新搜索", Search);
        }

        void Search()
        {
            if (playback != null) { Notice("正在投屏", "请先结束本机投屏，再搜索其他电视。"); return; }
            Notice("正在搜索电视…", "请在电视上打开 MiTVCast。");
            onlineSearchDone = () =>
            {
                CloseDialog();
                ChooseOnlineTV(entry, live);
            };
            // Join the existing discovery if it is already in progress.
            if (!searching) _ = RefreshAsync();
        }
    }

    private void CancelOnlineDialog()
    {
        onlineSearchDone = null;
        HideOnlineRemote();
        var request = onlineRequest;
        onlineRequest = null;
        request?.Cancel();
    }

    private void HideOnlineRemote()
    {
        onlineSeek = null;
        onlineRemote = null;
        OnlineRemote.Visibility = Visibility.Collapsed;
        OnlineRemote.IsEnabled = true;
    }

    private void RenderOnlinePosition(OnlineCast remote)
    {
        if (remote.CanSeek && onlineSeek == remote) return;
        onlineSeek = null;
        OnlineTimeline.Visibility = OnlineBack.Visibility = OnlineForward.Visibility = Show(remote.CanSeek);
        renderingOnlinePosition = true;
        OnlineTimeline.Maximum = remote.Duration;
        OnlineTimeline.Value = remote.Elapsed;
        renderingOnlinePosition = false;
        OnlinePosition.Text = remote.Live ? "直播" : Clock(remote.Elapsed) +
            (remote.CanSeek ? "  /  " + Clock(remote.Duration) : "");
    }

    private void StartOnlineSeek(object sender, DragStartedEventArgs e)
    {
        if (onlineRemote is { CanSeek: true } remote && OnlineRemote.IsEnabled) onlineSeek = remote;
    }

    private void OnlinePositionChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (renderingOnlinePosition || onlineRemote is not { CanSeek: true } remote || !OnlineRemote.IsEnabled) return;
        OnlinePosition.Text = Clock((int)e.NewValue) + "  /  " + Clock(remote.Duration);
        // Clicking the rail or using the keyboard changes the value without a thumb drag.
        if (onlineSeek == null) ControlOnline(sender, e);
    }

    private void EndOnlineSeek(object sender, DragCompletedEventArgs e)
    {
        if (onlineSeek is not { } remote || onlineRemote != remote) return;
        onlineSeek = null;
        if (e.Canceled || !remote.CanSeek) RenderOnlinePosition(remote);
        else ControlOnline(sender, e);
    }

    private async void ControlOnline(object sender, RoutedEventArgs e)
    {
        if (onlineRemote is not { } remote || !OnlineRemote.IsEnabled) return;
        OnlineRemote.IsEnabled = false;
        try
        {
            if (sender == OnlineStop) await remote.StopAsync();
            else if (sender == OnlineToggle) await remote.ToggleAsync();
            else if (sender == OnlineForward) await remote.SkipAsync(15);
            else if (sender == OnlineBack) await remote.SkipAsync(-15);
            else if (sender == OnlineTimeline) await remote.SeekAsync((int)OnlineTimeline.Value);
        }
        catch (Exception)
        {
            if (onlineRemote == remote)
                Notice("电视控制已断开", "可用电视遥控器继续操作。");
        }
        finally
        {
            if (onlineRemote == remote) OnlineRemote.IsEnabled = true;
        }
    }

    private async void SendOnline(OnlineEntry entry, bool live, Renderer tv)
    {
        if (lifetime.IsCancellationRequested || !Channels.CanCast(entry)) return;
        if (!devices.Any(d => d.IsReceiver && d.Control == tv.Control && d.LocalIP.Equals(tv.LocalIP) &&
            d.Name == tv.Name && string.Equals(d.ReceiverID, tv.ReceiverID, StringComparison.OrdinalIgnoreCase)))
        {
            Notice("电视已离线或更换", "请重新选择电视。");
            return;
        }
        string name = TVMessage.Clean(tv.Name, "MiTVCast TV", 32);
        Notice("正在连接电视…", $"《{entry.Title}》\n{name}  ·  {tv.Control.Authority}");
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        onlineRequest = request;
        try
        {
            // A manually entered address or incomplete discovery answer may lack
            // an ID. Learn it without sharing a stream, then pin it for handoff.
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
                if (onlineRequest != request) return;
                if (remote.State == "TRANSITIONING")
                {
                    HideOnlineRemote();
                    DialogTitle.Text = "电视正在加载…";
                    DialogCopy.Text = $"《{entry.Title}》\n{name} 已收到节目。关闭此窗口不会停止电视播放。";
                    return;
                }
                onlineRemote = remote;
                bool paused = remote.State == "PAUSED_PLAYBACK";
                DialogTitle.Text = paused ? "电视已暂停" : "电视已开始播放";
                DialogCopy.Text = $"《{entry.Title}》\n{name}  ·  关闭此窗口不影响电视播放。";
                RenderOnlinePosition(remote);
                OnlineRemote.Visibility = Visibility.Visible;
                OnlineToggle.Content = paused ? "继续" : "暂停";
            }, request.Token);
            if (onlineRequest == request)
            {
                DialogTitle.Text = "电视已停止播放";
                DialogCopy.Text = $"《{entry.Title}》";
            }
        }
        catch (Exception error)
        {
            if (onlineRequest != request || request.IsCancellationRequested) return;
            DialogTitle.Text = onlineRemote == null ? "未能确认电视播放" : "电视控制已断开";
            DialogCopy.Text = error is IOException ? error.Message : "请检查电视和网络，或点节目名称在本机播放。";
            AddOption("重新选择电视", () => ChooseOnlineTV(entry, live));
        }
        finally
        {
            if (onlineRequest == request)
            {
                onlineRequest = null;
                HideOnlineRemote();
            }
        }
    }
}
