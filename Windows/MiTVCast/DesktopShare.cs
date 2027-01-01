using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace MiTVCast;

// Created only in response to a verified MC2 desktop request. There is no
// permanent desktop listener, service or access to other Windows sessions.
internal sealed class DesktopShare
{
    // Retain only a local diagnostic for the most recent connection attempt.
    internal static bool LastRequestOffNetwork { get; private set; }
    private readonly PeerHost peers;
    private readonly string id, name;
    private readonly IPAddress remote;
    private readonly int sessionId;
    private readonly Action ended;
    private readonly Dispatcher ui = Dispatcher.CurrentDispatcher;
    private readonly CancellationTokenSource stop = new();
    private DesktopNetwork? network;
    private DesktopWire? wire;
    private DesktopInteraction? input;
    private Window? bar;
    private TcpListener? listener;
    private TcpClient? client;
    private bool stopped, started;
    private long lastCheck;
    private readonly Stopwatch clock = Stopwatch.StartNew();

    internal DesktopShare(PeerHost peers, PeerDevice mac, Action ended)
    {
        this.peers = peers;
        this.ended = ended;
        id = mac.Id;
        name = mac.Name;
        remote = mac.Address!;
        using var self = Process.GetCurrentProcess();
        sessionId = self.SessionId;
    }

    internal async Task<string> OpenAsync()
    {
        LastRequestOffNetwork = false;
        network = await Task.Run(DesktopNetwork.RequireCurrent);
        if (stopped) throw new OperationCanceledException();
        if (remote.AddressFamily != AddressFamily.InterNetwork ||
            !ReceiverBrowser.IsLanHost(remote, network.Local, network.Mask))
        {
            LastRequestOffNetwork = true;
            throw new IOException("发起连接的 Mac 与 Windows 不在同一授权网段。请让两台电脑连接同一个家庭网络。");
        }
        Check();
        peers.Changed += PeerChanged;
        SystemEvents.SessionSwitch += SessionChanged;
        SystemEvents.DisplaySettingsChanging += DisplayChanging;
        SystemEvents.DisplaySettingsChanged += DisplayChanging;
        SystemEvents.PowerModeChanged += PowerChanged;
        NetworkChange.NetworkAddressChanged += AddressChanged;
        var fresh = await Task.Run(() => new DesktopWire());
        if (stopped) { fresh.Dispose(); throw new OperationCanceledException(); }
        wire = fresh;
        Check();
        listener = new TcpListener(network.Local, DesktopWire.Port) { ExclusiveAddressUse = true };
        try { listener.Start(2); }
        catch (SocketException) { throw new IOException("Windows 无法启动本机桌面连接，请检查 TCP 18769。"); }
        stop.Token.Register(AbortTransport);
        stop.CancelAfter(12000);
        started = true;
        _ = RunAsync();
        return fresh.Offer;
    }

    private void PeerChanged()
    {
        if (!peers.CanShareWith(id, remote)) Stop();
    }

    private void Check()
    {
        if (stopped || stop.IsCancellationRequested || !peers.CanShareWith(id, remote) ||
            !DesktopInteraction.OnConsole(sessionId) || (bar != null && !bar.IsVisible))
            throw new IOException("桌面会话已失效或 Windows 已锁屏。");
    }

    private async Task CheckNetworkAsync()
    {
        var live = await Task.Run(DesktopNetwork.Current);
        if (live == null || live.Id != network!.Id || !live.Local.Equals(network.Local) || !live.Mask.Equals(network.Mask))
            throw new IOException("共享网络已变化。");
        Check();
        lastCheck = clock.ElapsedMilliseconds;
    }

    private async Task RunAsync()
    {
        var token = stop.Token;
        try
        {
            while (true)
            {
                var incoming = await listener!.AcceptTcpClientAsync();
                if (token.IsCancellationRequested) { incoming.Dispose(); return; }
                if (incoming.Client.RemoteEndPoint is IPEndPoint source && source.Address.Equals(remote))
                { client = incoming; break; }
                incoming.Dispose();
            }
            listener.Stop();
            client.NoDelay = true;
            client.SendBufferSize = 128 * 1024;
            using var stream = new SslStream(client.GetStream());
            var mode = await wire!.AuthenticateAsync(stream, id, token);
            bool automatic = mode == DesktopQuality.Automatic;
            var canvas = automatic ? await DesktopWire.ReadCanvasAsync(stream, token) : default;
            await CheckNetworkAsync();
            using var video = automatic
                ? new DesktopVideo(canvas, (w, h, ct) => wire.ResizeAsync(stream, w, h, ct))
                : new DesktopVideo(mode.width, mode.height, mode.fps);
            if (video.Width == 0)
            {
                // Native is unavailable. The Mac can offer a fixed preset instead.
                await DesktopWire.SizeAsync(stream, 0, 0, token);
                return;
            }
            bar = ShowIndicator();
            // Let WPF present the local stop control before sending any pixels.
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            Check();
            // Mode 9 uses stable, normalized coordinates across encoder changes.
            input = automatic ? new DesktopInteraction(32768, 32768) : new DesktopInteraction(video.Width, video.Height);
            await DesktopWire.SizeAsync(stream, video.Width, video.Height, token);
            stop.CancelAfter(7500);
            var receiving = EventsAsync(stream, video, token);
            var sending = video.RunAsync(frame => wire.FrameAsync(stream, frame, token), token);
            var observing = ObserveAsync(token);
            await Task.WhenAny(receiving, sending, observing);
            Stop();
            await Task.WhenAll(receiving, sending, observing);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // No peer-supplied text or event contents enter system logs.
            Debug.WriteLine("MiTVCast desktop ended: " + ex.GetType().Name);
        }
        finally
        {
            Stop();
            wire?.Dispose();
            stop.Dispose();
        }
    }

    private async Task ObserveAsync(CancellationToken token)
    {
        while (true)
        {
            await Task.Delay(500, token);
            Check();
            if (clock.ElapsedMilliseconds - lastCheck >= 1000) await CheckNetworkAsync();
        }
    }

    private async Task EventsAsync(SslStream stream, DesktopVideo video, CancellationToken token)
    {
        var packet = new byte[5];
        long start = clock.ElapsedMilliseconds;
        int count = 0;
        while (true)
        {
            await DesktopWire.ReadAsync(stream, packet, token);
            var now = clock.ElapsedMilliseconds;
            if (now - start >= 1000) { start = now; count = 0; }
            if (++count > 2000 || now - lastCheck > 3500) throw new InvalidDataException();
            Check();
            if (packet[0] == 0)
            {
                stop.CancelAfter(7500);
                await wire!.PongAsync(stream, packet, token);
            }
            else if (packet[0] == 5) video.RequestCanvas(packet);
            else input!.Apply(packet);
            if (count % 16 == 0) await Dispatcher.Yield(DispatcherPriority.Background);
        }
    }

    private Window ShowIndicator()
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 6, 8, 6) };
        panel.Children.Add(new TextBlock
        {
            Text = $"●  {name}  ·  {remote}  正在查看和控制主屏幕",
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = Math.Min(410, SystemParameters.WorkArea.Width * .55),
            Foreground = Brushes.White, FontSize = 14, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        });
        var disconnect = new Button { Content = "立即断开", Padding = new Thickness(10, 4, 10, 4) };
        disconnect.Click += (_, _) => Stop();
        panel.Children.Add(disconnect);
        var window = new Window
        {
            Title = "MiTVCast · 正在共享主屏幕", WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight, ShowActivated = false, ShowInTaskbar = true, Topmost = true,
            Background = new SolidColorBrush(Color.FromRgb(151, 38, 50)), Content = panel, Top = SystemParameters.WorkArea.Top
        };
        window.SizeChanged += (_, _) => window.Left = SystemParameters.WorkArea.Left +
            Math.Max(0, (SystemParameters.WorkArea.Width - window.ActualWidth) / 2);
        window.Closed += (_, _) => { bar = null; Stop(); };
        window.StateChanged += (_, _) => { if (window.WindowState != WindowState.Normal) Stop(); };
        window.Show();
        return window;
    }

    private void AbortTransport()
    {
        try { listener?.Stop(); } catch (SocketException) { }
        try { client?.Close(); } catch (SocketException) { }
    }

    private void EndFromSystem()
    {
        if (!ui.HasShutdownStarted) ui.BeginInvoke(DispatcherPriority.Send, new Action(Stop));
    }

    private void DisplayChanging(object? sender, EventArgs e) => EndFromSystem();
    private void SessionChanged(object sender, SessionSwitchEventArgs e) => EndFromSystem();
    private void AddressChanged(object? sender, EventArgs e) => EndFromSystem();
    private void PowerChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) EndFromSystem();
    }

    internal void Stop()
    {
        if (stopped) return;
        stopped = true;
        peers.Changed -= PeerChanged;
        SystemEvents.SessionSwitch -= SessionChanged;
        SystemEvents.DisplaySettingsChanging -= DisplayChanging;
        SystemEvents.DisplaySettingsChanged -= DisplayChanging;
        SystemEvents.PowerModeChanged -= PowerChanged;
        NetworkChange.NetworkAddressChanged -= AddressChanged;
        stop.Cancel();
        if (!started)
        {
            AbortTransport();
            wire?.Dispose();
            stop.Dispose();
        }
        input?.Dispose();
        bar?.Close();
        ended();
    }
}
