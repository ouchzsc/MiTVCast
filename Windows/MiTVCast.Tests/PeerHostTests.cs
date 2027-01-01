using System.IO;
using System.Net;
using System.Text;

namespace MiTVCast.Tests;

internal static class PeerHostTests
{
    private sealed class Link : IPeerLink
    {
        public event Action<byte[], IPAddress>? Received;
        public bool Ready { get; private set; }
        public Link Other = null!;
        public IPAddress Address;
        public bool LoseReply;
        public byte[] Last = Array.Empty<byte>();

        public Link(string ip) => Address = IPAddress.Parse(ip);
        public void Stop() => Ready = false;
        public void Discover(byte[] find) { Ready = true; Send(Other.Address, find); }
        public void Send(IPAddress address, byte[] packet)
        {
            if (!Ready || !Other.Ready || !address.Equals(Other.Address)) return;
            if (LoseReply && Encoding.ASCII.GetString(packet).Contains("|ok|")) { LoseReply = false; return; }
            Last = packet;
            Other.Received?.Invoke(packet, Address);
        }
    }

    public static async Task RunAsync(string folder, Action<bool, string> check)
    {
        var one = new Link("192.168.1.18");
        var two = new Link("192.168.1.19");
        one.Other = two;
        two.Other = one;
        var root = Path.Combine(folder, Guid.NewGuid().ToString("N"));
        string aFile = Path.Combine(root, "a.bin");
        string bFile = Path.Combine(root, "b.bin");
        var calls = new List<string>();
        Task<string> Dispatch(string id, string op) { calls.Add(op); return Task.FromResult(op + " succeeded"); }
        const string identifier = "5D593BDF-AF31-41AC-94E3-3DF276ADB801";
        string offer = $"49152,{identifier},1.9.2,3,{new string('a', 64)},{Convert.ToBase64String(new byte[64])}";
        var received = new List<(string id, IPAddress address, int port, Guid token)>();
        bool busy = false;
        void Accept(string id, IPAddress address, LanRelease release)
        {
            if (busy) throw new IOException("正在投屏。");
            received.Add((id, address, release.Port, release.Token));
        }
        try
        {
            const string studio = "Mira's Studio", laptop = "Leo's Laptop";
            using var a = new PeerHost(aFile, Dispatch, one, Accept, deviceName: studio);
            using var b = new PeerHost(bFile, Dispatch, two, deviceName: laptop);
            a.Restore();
            b.Restore();
            var legacy = PeerSettings.Decode("{\"Enabled\":false,\"Trust\":{\"old\":{\"Updates\":true}}}");
            check(!legacy.Enabled && !legacy.Limits.Any(), "migration honors disabled setting and clears legacy authorization");
            check(a.Enabled && b.Enabled && one.Ready && two.Ready, "automatic discovery at first launch");
            var target = b.Devices.Single();
            using var identity = PeerIdentity.Import(PeerSettings.Read(bFile).Identity);
            byte[] Signed(string op, string value = "") =>
                PeerPacket.Create(identity, target.Id, PeerPacket.RandomHex(), op, b.Name, value, PeerPacket.Now);
            PeerPacket? Reply() => PeerPacket.Parse(one.Last, identity.Id, PeerPacket.Now);
            two.Send(one.Address, Signed("show"));
            two.Send(one.Address, Signed("lanup1", offer));
            check(!calls.Any() && !received.Any(), "signed command without prior challenge response does not execute");
            a.Discover();
            var sender = a.Devices.Single();
            check(a.Name == studio && target.Name == studio && b.Name == laptop && sender.Name == laptop,
                "signed discovery preserves each computer's exact device name including spaces and apostrophes");
            two.Send(one.Address, Signed("desk1"));
            check(!calls.Any() && !a.CanShareWith(sender.Id, two.Address),
                "a Windows peer cannot start a Mac desktop session");
            two.Send(one.Address, Signed("lanup1", offer));
            check(!received.Any() && Reply()?.Op == "err", "Windows cannot offer a Mac LAN update");
            sender.Platform = "Mac";
            check(a.CanShareWith(sender.Id, two.Address) && !a.CanShareWith(sender.Id, one.Address),
                "desktop requests are bound to the discovered Mac address");
            a.Grant(sender, PeerAccess.None);
            check(!a.CanShareWith(sender.Id, two.Address), "revocation stops desktop access");
            a.Grant(sender, PeerAccess.Control);
            two.Send(one.Address, Signed("lanup1", offer));
            check(!received.Any() && Reply()?.Op == "err" && !a.AllowsLanUpdate(sender.Id, two.Address),
                "Control permission alone cannot authorize a LAN update");
            a.Grant(sender, PeerAccess.Update);
            busy = true;
            two.Send(one.Address, Signed("lanup1", offer));
            check(!received.Any() && Reply() is { Op: "err", Value: "正在投屏。" }, "Busy receiver signs a specific refusal");
            busy = false;
            var lan = Signed("lanup1", offer);
            two.Send(one.Address, lan);
            var accepted = one.Last;
            two.Send(one.Address, lan);
            check(received.Count == 1 && received[0].id == sender.Id && received[0].address.Equals(two.Address) &&
                received[0].port == 49152 && received[0].token == Guid.Parse(identifier) &&
                Reply() is { Op: "ok", Value: "LAN1" } && accepted.SequenceEqual(one.Last) && !calls.Any(),
                "LAN1 acknowledges a single typed transfer bound to the discovered Mac IP");
            check(a.AllowsLanUpdate(sender.Id, two.Address) && !a.AllowsLanUpdate(sender.Id, one.Address),
                "Transfer authorization remains scoped to the discovered address");
            var address = two.Address;
            two.Address = IPAddress.Parse("192.168.1.142");
            two.Send(one.Address, Signed("lanup1", offer));
            two.Address = address;
            sender.LastSeen -= 16;
            two.Send(one.Address, Signed("lanup1", offer));
            check(received.Count == 1 && !a.AllowsLanUpdate(sender.Id, two.Address),
                "Changed address or expired discovery cannot authorize transfer");
            sender.LastSeen = PeerPacket.Now;
            sender.Platform = "Windows";
            check(target.RemoteAccess == PeerAccess.Update && sender.RemoteAccess == PeerAccess.Update &&
                target.Online && sender.Online, "mutual control and update enabled after signed discovery");
            var initialIp = two.Address;
            two.Address = IPAddress.Parse("192.168.1.141");
            two.Send(one.Address, Signed("show"));
            check(!calls.Any(), "even a known signer must use its recently discovered address");
            two.Address = initialIp;
            sender.LastSeen -= 16;
            two.Send(one.Address, Signed("show"));
            check(!calls.Any(), "expired discovery cannot authorize a command");
            a.Discover();
            sender = a.Devices.Single();
            check(await b.RequestAsync(target, "show") == "show succeeded", "no code or other local action required");
            a.Grant(sender, PeerAccess.Control);
            two.Send(one.Address, Signed("update"));
            b.Discover();
            check(calls.Count == 1 && target.RemoteAccess == PeerAccess.Control &&
                sender.RemoteAccess == PeerAccess.Update, "local update restriction only affects incoming updates");
            a.Grant(sender, PeerAccess.Update);
            b.Discover();
            check(target.RemoteAccess == PeerAccess.Update && b.AllowsUpdate(target.Id), "restore default access");
            one.LoseReply = true;
            await b.RequestAsync(target, "update");
            var replay = two.Last;
            check(calls.SequenceEqual(new[] { "show", "update" }), "lost reply does not cause duplicate installation");
            a.Dispose();
            using var restored = new PeerHost(aFile, Dispatch, one, deviceName: studio);
            restored.Restore();
            two.Send(one.Address, replay);
            check(calls.Count == 2 && restored.AllowsUpdate(sender.Id) && restored.ShortId == target.ShortId,
                "identity and local grants survive restart, duplicate requests do not");
            var known = restored.Devices.Single();
            restored.Grant(known, PeerAccess.Control);
            try { await b.RequestAsync(target, "update"); throw new Exception("revoked update"); }
            catch (IOException) { check(calls.Count == 2, "revoking permission takes effect before next discovery"); }
            one.Address = IPAddress.Parse("192.168.1.27");
            b.Discover();
            check(target.Address!.Equals(one.Address) && await b.RequestAsync(target, "status") == "status succeeded",
                "same identity after DHCP reassignment");
            restored.Discover();
            check(await restored.RequestAsync(known, "pause") == "pause succeeded", "other direction also controls automatically");
            using var impersonator = PeerIdentity.Generate();
            two.Send(one.Address, PeerPacket.Create(impersonator, target.Id, PeerPacket.RandomHex(), "show", b.Name, "", PeerPacket.Now));
            check(calls.Count == 4, "another key with same name and IP must first pass discovery");
            restored.Grant(known, PeerAccess.None);
            two.Send(one.Address, Signed("show"));
            check(calls.Count == 4 && !restored.AllowsUpdate(sender.Id), "revoked identity cannot execute commands");
            check(PeerSettings.Read(aFile).Limits[sender.Id].AllowControl == false,
                "device-specific restriction persists");
            b.Discover();
            check(target.RemoteAccess == PeerAccess.None, "remote receives restricted status on next discovery");
            restored.Enable(false);
            check(!one.Ready && !PeerSettings.Read(aFile).Enabled, "disabling stops listener and is saved");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
