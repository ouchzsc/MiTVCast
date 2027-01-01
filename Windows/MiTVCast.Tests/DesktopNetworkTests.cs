using System.IO;
using System.Net;
using System.Text;
using Access = MiTVCast.DesktopNetwork.Access;

namespace MiTVCast.Tests;

internal static class DesktopNetworkTests
{
    public static void Run(Action<bool, string> check)
    {
        var profile = Guid.NewGuid();
        var adapter = Guid.NewGuid();
        IPAddress Ip(string value) => IPAddress.Parse(value);
        var lan = Ip("192.168.1.18");
        var mask = Ip("255.255.255.0");
        var single = new[] { (profile, "家庭", 1, 0x40) };
        DesktopNetwork? Network(string ip = "192.168.1.18", string subnet = "255.255.255.0",
            int category = 1, int connected = 0x40, string name = "家庭") =>
            DesktopNetwork.Choose(adapter, Ip(ip), Ip(subnet), new[] { (profile, name, category, connected) });
        var first = Network() ?? throw new Exception("Missing private network.");
        check(first.Local.Equals(lan) && first.Mask.Equals(mask) && first.Name == "家庭", "one private profile");
        check(Network("192.168.1.147")?.Id == first.Id, "DHCP preserves network identity");
        var saved = DesktopNetwork.ParseId(Encoding.ASCII.GetBytes(first.Id));
        check(saved == first.Id && DesktopNetwork.Evaluate(saved, Network("192.168.1.147"), false) == Access.Authorized,
            "Existing desktop-network v1 binding remains authorized after DHCP");
        foreach (string invalid in new[]
        {
            "", "invalid", first.Id + " ", " " + first.Id, first.Id.Replace(':', '/'),
            new string('A', 32) + ":" + adapter.ToString("N"),
            Guid.Empty.ToString("N") + ":" + adapter.ToString("N"),
            profile.ToString("N") + ":" + Guid.Empty.ToString("N"),
            profile.ToString("D") + ":" + adapter.ToString("D"),
            new string('z', 32) + ":" + adapter.ToString("N")
        })
        {
            try
            {
                DesktopNetwork.ParseId(Encoding.ASCII.GetBytes(invalid));
                throw new Exception("Accepted malformed desktop grant.");
            }
            catch (IOException ex)
            {
                check(ex.Message == "无法读取或解密已保存的桌面授权。" && ex.InnerException == null,
                    "Reject noncanonical grants without exposing saved values");
            }
        }
        check(DesktopNetwork.Evaluate(null, first, false) == Access.NotSaved &&
            DesktopNetwork.Evaluate(saved, first, true) == Access.Unreadable &&
            DesktopNetwork.Evaluate(saved, null, false) == Access.NoNetwork &&
            DesktopNetwork.Evaluate(saved, Network(category: 0), false) == Access.NoNetwork,
            "Missing, revoked, inaccessible and ineligible desktop grants never authorize");
        check(DesktopNetwork.Evaluate(saved, DesktopNetwork.Choose(Guid.NewGuid(), lan, mask, single), false) == Access.Mismatch &&
            DesktopNetwork.Evaluate(saved, DesktopNetwork.Choose(adapter, lan, mask,
                new[] { (Guid.NewGuid(), "家庭", 1, 0x40) }), false) == Access.Mismatch,
            "Different adapters and profiles have a separate diagnostic from a missing grant");
        var labels = Enum.GetValues(typeof(Access)).Cast<Access>().Select(DesktopNetwork.Describe).ToArray();
        check(labels.Distinct().Count() == labels.Length && labels.All(s => s.Length < 32 &&
            !s.Contains(first.Name) && !s.Contains(first.Local.ToString()) && !s.Contains(first.Id) &&
            !s.Any(char.IsControl)), "Desktop status is short, distinct and free of network identifiers");
        check(DesktopNetwork.Choose(Guid.NewGuid(), lan, mask, single)?.Id != first.Id &&
              DesktopNetwork.Choose(adapter, lan, mask, new[] { (Guid.NewGuid(), "家庭", 1, 0x40) })?.Id != first.Id,
              "same IP or name cannot transfer a desktop grant to another NIC or profile");
        check(DesktopNetwork.Choose(Guid.Empty, lan, mask, single) == null &&
              DesktopNetwork.Choose(adapter, lan, mask, new[] { (Guid.Empty, "家庭", 1, 0x40) }) == null &&
              DesktopNetwork.Choose(adapter, lan, mask, Array.Empty<(Guid, string, int, int)>()) == null &&
              DesktopNetwork.Choose(adapter, lan, mask, single.Concat(single).ToArray()) == null, "reject missing or ambiguous identities");
        check(Network(category: 0) == null && Network(category: 2) == null && Network(category: -1) == null &&
              Network(connected: 0x400) == null && Network(connected: 1) == null && Network(connected: -1) == null,
              "reject public, domain, unknown and offline profiles");
        check(Network("172.16.0.5", "255.240.0.0", connected: 0x10) != null &&
              Network("10.2.3.4", "255.0.0.0", connected: 0x20) != null, "physical private LAN need not have internet");
        foreach (var address in new[] { "127.0.0.1", "::1", "169.254.1.1", "172.32.1.2", "192.168.1.0", "192.168.1.255", "224.0.0.8" })
            check(Network(address) == null, "reject non-LAN host " + address);
        foreach (var netmask in new[] { "0.0.0.0", "255.0.0.0", "255.255.255.254", "255.255.255.255", "255.255.253.0" })
            check(Network(subnet: netmask) == null, "reject invalid network range " + netmask);
        check(Network(name: " ") == null && Network(name: "\u202Ehome") == null &&
              Network(name: "home\nprofile") == null, "reject deceptive profile labels");
        check(DesktopNetwork.PhysicalReady(1, 1, 1) && DesktopNetwork.PhysicalReady(5, 1, 1) &&
             !DesktopNetwork.PhysicalReady(4, 1, 1) && !DesktopNetwork.PhysicalReady(3, 1, 1) &&
             !DesktopNetwork.PhysicalReady(9, 1, 1) && !DesktopNetwork.PhysicalReady(1, 2, 1) &&
             !DesktopNetwork.PhysicalReady(1, 1, 2), "only connected hardware interfaces are eligible");
        check(DesktopNetwork.Overlap(lan, mask, Ip("192.168.0.2"), Ip("255.255.0.0")) &&
             !DesktopNetwork.Overlap(lan, mask, Ip("192.168.0.2"), mask), "reject ambiguous overlapping routes");
    }
}
