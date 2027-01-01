using System.IO;
using System.Security.Authentication;
using System.Text;

namespace MiTVCast.Tests;

internal static class DesktopWireTests
{
    internal static void Run(Action<bool, string> check)
    {
        using var mac = PeerIdentity.Generate();
        using var other = PeerIdentity.Generate();
        using var wire = new DesktopWire();
        string hash = wire.Offer.Substring(5), nonce = PeerPacket.RandomHex();
        byte[] Answer(int mode) => new[] { (byte)mode }.Concat(
            Encoding.ASCII.GetBytes(mac.Proof($"MCD1|{hash}|{nonce}|{mode}"))).ToArray();
        check(PeerPacket.ValidHex(hash, 64) &&
            DesktopWire.Verify(Answer(0), mac.Id, hash, nonce) == (1280, 720, 30) &&
            DesktopWire.Verify(Answer(1), mac.Id, hash, nonce) == (1920, 1080, 30) &&
            DesktopWire.Verify(Answer(2), mac.Id, hash, nonce) == (1920, 1080, 60), "signed desktop quality modes");
        check(DesktopWire.Verify(Answer(3), mac.Id, hash, nonce) == (2560, 1440, 30) &&
            DesktopWire.Verify(Answer(4), mac.Id, hash, nonce) == (3840, 2160, 30) &&
            DesktopWire.Verify(Answer(5), mac.Id, hash, nonce) == (0, 0, 30),
            "signed MCD1 modes 3/4/5 select 1440p, 4K and the native primary at 30 fps");
        check(DesktopWire.Verify(Answer(6), mac.Id, hash, nonce) == (2560, 1440, 60) &&
            DesktopWire.Verify(Answer(7), mac.Id, hash, nonce) == (3840, 2160, 60) &&
            DesktopWire.Verify(Answer(8), mac.Id, hash, nonce) == (0, 0, 60),
            "signed MCD1 modes 6/7/8 select 1440p, 4K and the native primary at 60 fps");
        bool Refused(byte[] answer, string id, string pin, string challenge)
        {
            try { DesktopWire.Verify(answer, id, pin, challenge); return false; }
            catch (AuthenticationException) { return true; }
        }
        var edited = Answer(0);
        edited[0] = 2;
        check(Refused(Answer(0), other.Id, hash, nonce) && Refused(Answer(0), mac.Id, hash, PeerPacket.RandomHex()) &&
            Refused(Answer(0), mac.Id, new string('0', 64), nonce) && Refused(edited, mac.Id, hash, nonce) &&
            Refused(Answer(9), mac.Id, hash, nonce) && Refused(Array.Empty<byte>(), mac.Id, hash, nonce),
            "desktop does not accept wrong identities, modes, tokens, certificates or damaged answers");
        var native = Answer(5);
        native[0] = 4;
        var native60 = Answer(8);
        native60[0] = 5;
        check(Refused(native, mac.Id, hash, nonce) && Refused(native60, mac.Id, hash, nonce),
            "desktop signatures bind both resolution and frame rate");
        bool Valid(params byte[] packet) => DesktopInteraction.Valid(packet, 1280, 720);
        check(Valid(1, 4, 255, 2, 207) && !Valid(1, 5, 0, 2, 207) && !Valid(1, 4, 255, 2, 208)
            && Valid(2, 3, 1, 0, 0) && !Valid(2, 4, 0, 0, 0) && !Valid(2, 1, 2, 0, 0) &&
            Valid(3, 255, 136, 0, 120) && !Valid(3, 0, 0), "mouse input is bounded to the displayed frame");
        check(DesktopInteraction.Valid(new byte[] { 1, 14, 255, 8, 111 }, 3840, 2160) &&
            !DesktopInteraction.Valid(new byte[] { 1, 15, 0, 8, 111 }, 3840, 2160) &&
            DesktopInteraction.Valid(new byte[] { 1, 8, 111, 15, 255 }, 2160, 4096) &&
            !DesktopInteraction.Valid(new byte[] { 1, 8, 111, 16, 0 }, 2160, 4096),
            "mouse bounds use actual 4K and portrait frame edges");
        check(Valid(4, 0x25, 1, 16, 0) && Valid(4, 0xa2, 0, 0, 0) && !Valid(4, 0x5b, 1, 0, 0)
            && !Valid(4, 65, 0, 255, 0) && !Valid(4, 65, 2, 0, 0) && !Valid(255, 0, 0, 0, 0),
            "keyboard events are limited to mapped keys and flags");
        using var ms = new MemoryStream();
        DesktopWire.SizeAsync(ms, 1280, 720, default).GetAwaiter().GetResult();
        var buffer = new byte[] { 0, 0, 0, 0, 0, 0, 1, 5, 1, 97, 98 };
        wire.FrameAsync(ms, new ArraySegment<byte>(buffer, 4, 5), default).GetAwaiter().GetResult();
        wire.PongAsync(ms, new byte[] { 0, 1, 2, 3, 4 }, default).GetAwaiter().GetResult();
        check(ms.ToArray().SequenceEqual(new byte[] { 5, 0, 2, 208, 0, 0, 0, 5, 0, 0, 1, 5, 1,
              0, 0, 0, 0, 1, 2, 3, 4 }), "video and heartbeat boundaries exclude unused buffer capacity");
        try { _ = wire.FrameAsync(ms, new ArraySegment<byte>(buffer), default); throw new Exception("missing frame prefix"); }
        catch (InvalidDataException) { check(true, "video cannot overwrite payload when header space is missing"); }
        using var sizes = new MemoryStream();
        DesktopWire.SizeAsync(sizes, 3840, 2160, default).GetAwaiter().GetResult();
        DesktopWire.SizeAsync(sizes, 2160, 4096, default).GetAwaiter().GetResult();
        DesktopWire.SizeAsync(sizes, 0, 0, default).GetAwaiter().GetResult();
        check(sizes.ToArray().SequenceEqual(new byte[] { 15, 0, 8, 112, 8, 112, 16, 0, 0, 0, 0, 0 }),
            "big-endian 4-byte frame sizes include the native refusal marker");
        try { DesktopWire.ReadAsync(ms, new byte[1], default).GetAwaiter().GetResult(); throw new Exception("accepted EOF"); }
        catch (EndOfStreamException) { check(true, "incomplete packet closes connection"); }
    }
}
