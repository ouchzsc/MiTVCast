using Microsoft.Win32;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace MiTVCast;

// Both Setup and the foreground app use the current user's choice. Neither the LAN
// discovery protocol nor an application update can create a desktop grant.
internal sealed class DesktopNetwork
{
    private const string Key = @"Software\MiTVCast";
    private const string Value = "DesktopNetworkV1";
    private static readonly byte[] Purpose = Encoding.ASCII.GetBytes("MiTVCast desktop network v1");
    private static volatile bool revoked;
    public string Name { get; }
    public string Id { get; }
    public IPAddress Local { get; }
    public IPAddress Mask { get; }

    private DesktopNetwork(string name, Guid profile, Guid adapter, IPAddress local, IPAddress mask)
    {
        Name = name;
        Id = profile.ToString("N") + ":" + adapter.ToString("N");
        Local = local;
        Mask = mask;
    }

    public static bool HasGrant
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(Key);
            return key?.GetValue(Value, null, RegistryValueOptions.DoNotExpandEnvironmentNames) != null;
        }
    }

    public static DesktopNetwork? Current()
    {
        try
        {
            if (revoked) return null;
            using var key = Registry.CurrentUser.OpenSubKey(Key);
            if (key?.GetValue(Value, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not byte[] grant ||
                grant.Length is < 1 or > 4096) return null;
            var choice = Encoding.ASCII.GetString(ProtectedData.Unprotect(grant, Purpose, DataProtectionScope.CurrentUser));
            var live = Candidate();
            return !revoked && live?.Id == choice ? live : null;
        }
        catch { return null; } // No registry, DPAPI or network information means no access.
    }

    public void Allow()
    {
        // A button authorizes only the exact profile displayed, even if the PC
        // roams just as the user clicks. A later DHCP lease may change the address.
        var live = Candidate();
        if (live == null || live.Id != Id || live.Name != Name || !Local.Equals(live.Local) || !Mask.Equals(live.Mask))
            throw new IOException("网络已经变化，请重新核对当前的专用网络。");
        var grant = ProtectedData.Protect(Encoding.ASCII.GetBytes(Id), Purpose, DataProtectionScope.CurrentUser);
        using var key = Registry.CurrentUser.CreateSubKey(Key);
        key.SetValue(Value, grant, RegistryValueKind.Binary);
        revoked = false;
    }

    public static void Disable()
    {
        revoked = true;
        using var key = Registry.CurrentUser.OpenSubKey(Key, writable: true);
        key?.DeleteValue(Value, throwOnMissingValue: false);
        if (HasGrant) throw new IOException("请检查当前用户的设置写入权限。");
    }

    public static DesktopNetwork? Candidate()
    {
        try
        {
            if (!Environment.UserInteractive) return null;
            using var user = WindowsIdentity.GetCurrent();
            if (new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator)) return null;
            Guid adapter = Guid.Empty;
            UnicastIPAddressInformation? binding = null;
            var all = new List<UnicastIPAddressInformation>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    !nic.Supports(NetworkInterfaceComponent.IPv4)) continue;
                var props = nic.GetIPProperties();
                var ips = props.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).ToArray();
                all.AddRange(ips);
                if (ips.Length == 0 || nic.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or
                    NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet or
                    NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx)) continue;
                var row = new InterfaceRow { Index = (uint)props.GetIPv4Properties().Index };
                if (row.Index == 0 || GetIfEntry2(ref row) != 0 || row.Guid == Guid.Empty ||
                    !Guid.TryParse(nic.Id, out var id) || id != row.Guid) return null;
                if ((row.Flags & 1) == 0) continue; // Virtual NIC.
                if (binding != null || ips.Length != 1 || !PhysicalReady(row.Flags, row.Oper, row.Media) ||
                    ips[0].DuplicateAddressDetectionState != DuplicateAddressDetectionState.Preferred) return null;
                binding = ips[0];
                adapter = id;
            }
            if (binding == null || binding.IPv4Mask == null) return null;
            // A VPN or virtual switch with an overlapping network makes the route ambiguous.
            foreach (var other in all)
            {
                if (ReferenceEquals(other, binding)) continue;
                if (other.IPv4Mask == null || Overlap(binding.Address, binding.IPv4Mask, other.Address, other.IPv4Mask)) return null;
            }
            return Choose(adapter, binding.Address, binding.IPv4Mask, Profiles(adapter));
        }
        catch { return null; }
    }

    internal static bool PhysicalReady(byte flags, uint oper, uint media) =>
        (flags & ~4) == 1 && oper == 1 && media == 1; // Hardware, optional connector, up and connected.

    private static uint Bits(IPAddress ip) => (uint)IPAddress.NetworkToHostOrder(BitConverter.ToInt32(ip.GetAddressBytes(), 0));

    internal static bool Overlap(IPAddress a, IPAddress maskA, IPAddress b, IPAddress maskB) =>
        ((Bits(a) ^ Bits(b)) & Bits(maskA) & Bits(maskB)) == 0;

    internal static DesktopNetwork? Choose(Guid adapter, IPAddress local, IPAddress mask,
        IReadOnlyList<(Guid Profile, string Name, int Category, int Connectivity)> profiles)
    {
        if (adapter == Guid.Empty || profiles.Count != 1 || local.AddressFamily != AddressFamily.InterNetwork ||
            mask.AddressFamily != AddressFamily.InterNetwork) return null;
        var (profile, name, category, connectivity) = profiles[0];
        // NLM_NETWORK_CATEGORY_PRIVATE and an active IPv4 subnet / LAN / Internet.
        if (profile == Guid.Empty || category != 1 || (connectivity & 0x70) == 0 || (connectivity & ~0x772) != 0 ||
            string.IsNullOrWhiteSpace(name) || name.Length > 128 ||
            name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format or
                System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator)) return null;
        uint ip = Bits(local), net = Bits(mask), hosts = ~net;
        uint minimum = ip >> 24 == 10 ? 0xff000000u : ip >> 20 == 0xac1 ? 0xfff00000u :
            ip >> 16 == 0xc0a8 ? 0xffff0000u : 0;
        if (minimum == 0 || net < minimum || hosts < 3 || (hosts & (hosts + 1)) != 0 ||
            (ip & hosts) == 0 || (ip & hosts) == hosts) return null;
        return new DesktopNetwork(name, profile, adapter, local, mask);
    }

    private static List<(Guid, string, int, int)> Profiles(Guid adapter)
    {
        var results = new List<(Guid, string, int, int)>();
        var manager = (IManager)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"), true)!)!;
        try
        {
            var list = manager.GetNetworkConnections();
            try
            {
                for (int i = 0; i < 128; ++i)
                {
                    int result = list.Next(1, out var connection, out var count);
                    if (result == 1 && count == 0) return results;
                    if (result != 0 || count != 1 || connection == null) break;
                    try
                    {
                        if (connection.GetAdapterId() != adapter || !connection.IsConnected()) continue;
                        var profile = connection.GetNetwork();
                        try
                        {
                            results.Add((profile.GetNetworkId(), profile.GetName(), profile.GetCategory(), connection.GetConnectivity()));
                        }
                        finally { Marshal.ReleaseComObject(profile); }
                    }
                    finally { Marshal.ReleaseComObject(connection); }
                }
            }
            finally { Marshal.ReleaseComObject(list); }
        }
        finally { Marshal.ReleaseComObject(manager); }
        throw new IOException("无法确认当前网络。");
    }

    // MIB_IF_ROW2 (Windows SDK netioapi.h). Use only the fixed fields we need.
    [StructLayout(LayoutKind.Explicit, Size = 1352)]
    private struct InterfaceRow
    {
        [FieldOffset(8)] public uint Index;
        [FieldOffset(12)] public Guid Guid;
        [FieldOffset(1152)] public byte Flags;
        [FieldOffset(1156)] public uint Oper;
        [FieldOffset(1164)] public uint Media;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIfEntry2(ref InterfaceRow row);

    // Network List Manager dual interfaces in native vtable order (netlistmgr.h).
    [ComImport, Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IManager
    {
        object GetNetworks(int flags);
        IProfile GetNetwork(Guid id);
        IConnections GetNetworkConnections();
    }

    [ComImport, Guid("DCB00006-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IConnections
    {
        object NewEnum();
        [PreserveSig] int Next(uint count, [MarshalAs(UnmanagedType.Interface)] out IConnection connection, out uint fetched);
    }

    [ComImport, Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IConnection
    {
        IProfile GetNetwork();
        [return: MarshalAs(UnmanagedType.VariantBool)] bool IsConnectedToInternet();
        [return: MarshalAs(UnmanagedType.VariantBool)] bool IsConnected();
        int GetConnectivity();
        Guid GetConnectionId();
        Guid GetAdapterId();
    }

    [ComImport, Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IProfile
    {
        [return: MarshalAs(UnmanagedType.BStr)] string GetName();
        void SetName(string name);
        string GetDescription();
        void SetDescription(string description);
        Guid GetNetworkId();
        int GetDomainType();
        IConnections GetNetworkConnections();
        void GetTimeCreatedAndConnected(out uint a, out uint b, out uint c, out uint d);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool IsConnectedToInternet();
        [return: MarshalAs(UnmanagedType.VariantBool)] bool IsConnected();
        int GetConnectivity();
        int GetCategory();
    }
}
