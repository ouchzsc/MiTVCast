using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace MiTVCast;

internal interface IPeerLink
{
    event Action<byte[], IPAddress>? Received;
    bool Ready { get; }
    void Discover(byte[] find);
    void Send(IPAddress address, byte[] packet);
    void Stop();
}

internal sealed class PeerLan : IPeerLink
{
    private const int Port = 18768;
    private const uint HandleFlagInherit = 1;

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    private UdpClient? udp;
    private (IPAddress local, IPAddress mask)[] networks = Array.Empty<(IPAddress, IPAddress)>();
    public event Action<byte[], IPAddress>? Received;
    public bool Ready => udp != null;

    internal static UdpClient OpenDiscoverySocket(IPEndPoint local)
    {
        var socket = new UdpClient(AddressFamily.InterNetwork);
        try
        {
            // On .NET Framework the upgrade helper (or FFmpeg) can inherit the socket
            // and keep the old port reserved even after the original process exits.
            if (Environment.OSVersion.Platform == PlatformID.Win32NT &&
                !SetHandleInformation(socket.Client.Handle, HandleFlagInherit, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            socket.ExclusiveAddressUse = true;
            socket.EnableBroadcast = true;
            socket.Client.Bind(local);
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    public void Discover(byte[] find)
    {
        networks = Discovery.LanAddresses().Where(n =>
            IsPrivate(n.local) && n.mask.GetAddressBytes().Any(b => b != 0)).ToArray();
        if (networks.Length == 0) throw new IOException("请连接家庭无线或有线网络。");
        if (udp == null)
        {
            var socket = OpenDiscoverySocket(new IPEndPoint(IPAddress.Any, Port));
            udp = socket;
            _ = ReceiveAsync(socket);
        }
        foreach (var network in networks)
        {
            var local = network.local.GetAddressBytes();
            var mask = network.mask.GetAddressBytes();
            var broadcast = new IPAddress(local.Select((b, i) => (byte)(b | ~mask[i])).ToArray());
            if (!broadcast.Equals(network.local) && IsPrivate(broadcast)) Send(broadcast, find);
        }
    }

    public void Stop()
    {
        var socket = udp;
        udp = null;
        socket?.Dispose();
    }

    private static bool IsPrivate(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return b.Length == 4 && (b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168);
    }

    public void Send(IPAddress address, byte[] packet)
    {
        if (udp == null) return;
        try { udp.Send(packet, packet.Length, new IPEndPoint(address, Port)); }
        catch (SocketException) { } // A disconnected interface must not prevent using the others.
    }

    private async Task ReceiveAsync(UdpClient source)
    {
        int budget = 0;
        long second = 0;
        try
        {
            while (source == udp)
            {
                var incoming = await source.ReceiveAsync();
                if (source != udp) return;
                var endpoint = incoming.RemoteEndPoint;
                var ip = endpoint.Address;
                var now = PeerPacket.Now;
                if (now != second) { second = now; budget = 0; }
                if (++budget > 100) { await Task.Delay(100); continue; }
                if (endpoint.Port != Port || networks.Any(n => n.local.Equals(ip)) ||
                    !networks.Any(n => ReceiverBrowser.IsLanHost(ip, n.local, n.mask))) continue;
                Received?.Invoke(incoming.Buffer, ip);
                if (budget % 16 == 0) await Task.Yield();
            }
        }
        catch (Exception e) when (e is ObjectDisposedException or SocketException)
        {
            if (source == udp) { udp = null; source.Dispose(); }
        }
    }

}
