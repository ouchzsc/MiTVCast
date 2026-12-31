using System.Text;

namespace MiTVCast.Tests;

internal static class PeerPacketTests
{
    public static void Run(Action<bool, string> check)
    {
        string b = new('2', 32), nonce = new('3', 32);
        const long time = 1800000000;
        const string swift = "MC2|3bfb929bcfa57434da4c6d34b3c174dd|22222222222222222222222222222222|1800000000|" +
            "33333333333333333333333333333333|status|55S16ISR||BGiNPvOeZyc8NJQic+ssF77yLMbyGbfxCqvuMutyW8WZSsPTot+q8QZdOlQ/ONDbBC405IknX8uZC88Fu1v7nPY=." +
            "N6xLENsKZNa+1V0jYN36MztOE3aEUM7cUxGXbCg0WRmoX10j0f0Pl8QiTaNC9CJQNklJR4/5wMgsHsihWyhb9A==";
        var data = Encoding.ASCII.GetBytes(swift);
        var status = PeerPacket.Parse(data, b, time) ?? throw new Exception("missing peer status");
        check(status.Name == "电脑" && status.Op == "status" && status.From == "3bfb929bcfa57434da4c6d34b3c174dd",
            "verify macOS CryptoKit P-256 status packet");
        using var a = PeerIdentity.Generate();
        using var restored = PeerIdentity.Import(a.Export());
        check(a.Id == restored.Id && a.ShortId == a.Id.Substring(0, 8).ToUpperInvariant(), "stable public key identity");
        byte[] Encode(string op, string value = "") =>
            PeerPacket.Create(restored, op == "find" ? "*" : b, nonce, op, "电脑", value, time);
        check(PeerPacket.Parse(data, status.From, time) == null && PeerPacket.Parse(data, nonce, time) == null &&
            PeerPacket.Parse(data, b, time - 121) == null && PeerPacket.Parse(data, b, time + 121) == null &&
            PeerPacket.Parse(data, b, time + 120) != null, "receiver and timestamp binding");
        foreach (string op in new[] { "status", "play", "pause", "resume", "show", "stop", "check", "update", "desk1" })
        {
            check(PeerPacket.Parse(Encode(op), b, time)?.From == a.Id &&
                PeerPacket.Parse(Encode(op, "http://other.invalid"), b, time) == null,
                op + " is signed and accepts no parameters");
        }
        check(PeerPacket.Parse(Encode("find"), b, time)?.To == "*" &&
            PeerPacket.Parse(Encode("here", "Mac,0"), b, time)?.Nonce == nonce &&
            PeerPacket.Parse(Encode("here", "Windows,1"), b, time)?.Value == "Windows,1" &&
            PeerPacket.Parse(Encode("here", "Mac,2"), b, time)?.Value == "Mac,2" &&
            PeerPacket.Parse(Encode("here", "Mac,3"), b, time) == null &&
            PeerPacket.Parse(Encode("here", "Other,1"), b, time) == null, "signed discovery identifies remote permissions");
        check(PeerPacket.Parse(Encode("pair"), b, time) == null &&
            PeerPacket.Parse(Encode("ok", "invalid\r\n"), b, time) == null &&
            PeerPacket.Parse(Encode("ok", new string('电', 161)), b, time) == null &&
            PeerPacket.Parse(Encode("ok", "已暂停"), b, time)?.Value == "已暂停" &&
            PeerPacket.Parse(Encode("err", "未获授权"), b, time)?.Value == "未获授权" &&
            PeerPacket.Parse(new byte[1201], b, time) == null, "bounded signed replies and command allowlist");
        foreach (var op in new[] { "desktop", "install", "key", "mouse", "pin" })
            check(PeerPacket.Parse(Encode(op), b, time) == null, "remote messages cannot request " + op);
        foreach (string invalid in new[] { swift + "\n", swift.Replace("55S16ISR", "AA=="),
            swift.Replace("55S16ISR", "!"), swift.Replace("55S16ISR", "/w=="), swift + "|x", swift.Replace(nonce, "00"),
            swift.Replace("1800000000", "9223372036854775807"), swift.Replace("MC2", "MC1"),
            swift.Replace("status", "update"), swift.Replace(status.From, a.Id), swift.Replace("BGiNP", "AGiNP"),
            swift.Replace("N6xLEN", "M6xLEN"), swift.Substring(0, swift.LastIndexOf('|') + 1) + "-" })
            check(PeerPacket.Parse(Encoding.ASCII.GetBytes(invalid), b, time) == null, "reject malformed or tampered wire data");
        var cache = new PeerHistory();
        check(cache.Reserve(status, time, out _) && !cache.Reserve(status, time, out var empty) && empty == null,
            "an in-flight request cannot be duplicated");
        var ok = Encode("ok", "已完成");
        cache.Complete(status, ok);
        check(!cache.Reserve(status, time + 249, out var saved) && saved == ok &&
            cache.Reserve(status, time + 250, out _), "retry returns cached response until replay window expires");
    }
}
