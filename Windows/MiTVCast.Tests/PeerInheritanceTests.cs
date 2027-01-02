using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;

namespace MiTVCast.Tests;

internal static class PeerInheritanceTests
{
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetHandleInformation(IntPtr handle, out uint flags);

    public static void Run(Action<bool, string> check)
    {
        if (Environment.OSVersion.Platform != PlatformID.Win32NT) return;
        using var original = PeerLan.OpenDiscoverySocket(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = (IPEndPoint)original.Client.LocalEndPoint;
        check(original.ExclusiveAddressUse && original.EnableBroadcast &&
            GetHandleInformation(original.Client.Handle, out uint flags) && (flags & 1) == 0,
            "Exclusive peer discovery socket is not inheritable");

        // Like the updater, start a child before disposing the old socket. With no
        // input, the system sort utility waits for EOF without touching any files.
        using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sort.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true
        }) ?? throw new IOException("Could not start the socket inheritance test child.");
        try
        {
            original.Dispose();
            using var replacement = PeerLan.OpenDiscoverySocket(endpoint);
            check(!child.HasExited && endpoint.Equals(replacement.Client.LocalEndPoint),
                "Peer discovery can rebind its port while the update helper is still alive");
        }
        finally
        {
            child.StandardInput.Close();
            if (!child.WaitForExit(5000)) throw new TimeoutException("Socket inheritance test child did not exit.");
        }
    }
}
