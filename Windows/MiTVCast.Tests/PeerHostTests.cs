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
        try
        {
            using var a = new PeerHost(aFile, Dispatch, one);
            using var b = new PeerHost(bFile, Dispatch, two);
            a.Restore();
            b.Restore();
            var legacy = PeerSettings.Decode("{\"Enabled\":false,\"Trust\":{\"old\":{\"Updates\":true}}}");
            check(!legacy.Enabled && !legacy.Limits.Any(), "migration honors disabled setting and clears legacy authorization");
            check(a.Enabled && b.Enabled && one.Ready && two.Ready, "automatic discovery at first launch");
            var target = b.Devices.Single();
            using var identity = PeerIdentity.Import(PeerSettings.Read(bFile).Identity);
            byte[] Signed(string op) => PeerPacket.Create(identity, target.Id, PeerPacket.RandomHex(), op, b.Name, "", PeerPacket.Now);
            two.Send(one.Address, Signed("show"));
            check(!calls.Any(), "signed command without prior challenge response does not execute");
            a.Discover();
            var sender = a.Devices.Single();
            two.Send(one.Address, Signed("desk1"));
            check(!calls.Any() && !a.CanShareWith(sender.Id, two.Address),
                "a Windows peer cannot start a Mac desktop session");
            sender.Platform = "Mac";
            check(a.CanShareWith(sender.Id, two.Address) && !a.CanShareWith(sender.Id, one.Address),
                "desktop requests are bound to the discovered Mac address");
            a.Grant(sender, PeerAccess.None);
            check(!a.CanShareWith(sender.Id, two.Address), "revocation stops desktop access");
            a.Grant(sender, PeerAccess.Update);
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
            using var restored = new PeerHost(aFile, Dispatch, one);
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
