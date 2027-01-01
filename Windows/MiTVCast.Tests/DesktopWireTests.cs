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
        check(DesktopWire.Verify(Answer(9), mac.Id, hash, nonce) == DesktopQuality.Automatic &&
            DesktopQuality.Automatic == (-1, -1, 60), "signed MCD1 mode 9 selects automatic sizing at 60 fps");
        bool Refused(byte[] answer, string id, string pin, string challenge)
        {
            try { DesktopWire.Verify(answer, id, pin, challenge); return false; }
            catch (AuthenticationException) { return true; }
        }
        var edited = Answer(0);
        edited[0] = 2;
        check(Refused(Answer(0), other.Id, hash, nonce) && Refused(Answer(0), mac.Id, hash, PeerPacket.RandomHex()) &&
            Refused(Answer(0), mac.Id, new string('0', 64), nonce) && Refused(edited, mac.Id, hash, nonce) &&
            Refused(Answer(10), mac.Id, hash, nonce) && Refused(Answer(255), mac.Id, hash, nonce) &&
            Refused(Array.Empty<byte>(), mac.Id, hash, nonce),
            "desktop does not accept wrong identities, modes, tokens, certificates or damaged answers");
        var native = Answer(5);
        native[0] = 4;
        var native60 = Answer(8);
        native60[0] = 5;
        check(Refused(native, mac.Id, hash, nonce) && Refused(native60, mac.Id, hash, nonce),
            "desktop signatures bind both resolution and frame rate");
        var automatic = Answer(9);
        automatic[0] = 8;
        var promoted = Answer(8);
        promoted[0] = 9;
        check(Refused(automatic, mac.Id, hash, nonce) && Refused(promoted, mac.Id, hash, nonce),
            "a signed mode cannot be switched into or out of automatic sizing");
        CheckCanvas(check);
        CheckResize(wire, check);
        bool Valid(params byte[] packet) => DesktopInteraction.Valid(packet, 1280, 720);
        check(Valid(1, 4, 255, 2, 207) && !Valid(1, 5, 0, 2, 207) && !Valid(1, 4, 255, 2, 208)
            && Valid(2, 3, 1, 0, 0) && !Valid(2, 4, 0, 0, 0) && !Valid(2, 1, 2, 0, 0) &&
            Valid(3, 255, 136, 0, 120) && !Valid(3, 0, 0), "mouse input is bounded to the displayed frame");
        check(DesktopInteraction.Valid(new byte[] { 1, 14, 255, 8, 111 }, 3840, 2160) &&
            !DesktopInteraction.Valid(new byte[] { 1, 15, 0, 8, 111 }, 3840, 2160) &&
            DesktopInteraction.Valid(new byte[] { 1, 8, 111, 15, 255 }, 2160, 4096) &&
            !DesktopInteraction.Valid(new byte[] { 1, 8, 111, 16, 0 }, 2160, 4096),
            "mouse bounds use actual 4K and portrait frame edges");
        bool Normalized(params byte[] packet) => DesktopInteraction.Valid(packet, 32768, 32768);
        check(Normalized(1, 0, 0, 0, 0) && Normalized(1, 127, 255, 127, 255) &&
            !Normalized(1, 128, 0, 0, 0) && !Normalized(1, 0, 0, 128, 0) &&
            !Normalized(5, 5, 0, 2, 208), "automatic mouse coordinates span 0 to 32767 and exclude canvas commands");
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

    private sealed class SplitInput : MemoryStream
    {
        public SplitInput(byte[] bytes) : base(bytes) { }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            base.ReadAsync(buffer, offset, Math.Min(1, count), token);
    }

    private static void CheckCanvas(Action<bool, string> check)
    {
        bool Rejected(params byte[] packet)
        {
            try { DesktopWire.ParseCanvas(packet); return false; }
            catch (InvalidDataException) { return true; }
        }
        check(DesktopWire.ParseCanvas(new byte[] { 5, 0, 2, 32, 0 }) == (2, 8192) &&
            DesktopWire.ParseCanvas(new byte[] { 5, 32, 0, 0, 2 }) == (8192, 2) &&
            DesktopWire.ParseCanvas(new byte[] { 5, 32, 0, 32, 0 }) == (8192, 8192),
            "canvas bounds include both extremes independently of the encoded pixel budget");
        check(Rejected() && Rejected(5, 5, 0, 2) && Rejected(5, 5, 0, 2, 208, 0) &&
            Rejected(1, 5, 0, 2, 208) && Rejected(0, 5, 0, 2, 208), "canvas requires exactly one five-byte type 5 request");
        check(Rejected(5, 0, 0, 2, 208) && Rejected(5, 5, 0, 0, 0) &&
            Rejected(5, 5, 1, 2, 208) && Rejected(5, 5, 0, 2, 209) &&
            Rejected(5, 32, 2, 2, 208) && Rejected(5, 5, 0, 32, 2),
            "canvas rejects zero, odd and oversized dimensions on either axis");
        using var split = new SplitInput(new byte[] { 5, 10, 0, 5, 160, 5, 8, 112, 15, 0, 0, 1, 2, 3, 4 });
        check(DesktopWire.ReadCanvasAsync(split, default).GetAwaiter().GetResult() == (2560, 1440) &&
            DesktopWire.ReadCanvasAsync(split, default).GetAwaiter().GetResult() == (2160, 3840) && split.Position == 10,
            "fragmented canvas reads preserve big-endian dimensions and leave the next packet intact");
        try { DesktopWire.ReadCanvasAsync(split, default).GetAwaiter().GetResult(); throw new Exception("accepted heartbeat"); }
        catch (InvalidDataException) { check(true, "canvas reader enforces packet type"); }
        using var tail = new SplitInput(new byte[] { 5, 10, 0, 5 });
        try { DesktopWire.ReadCanvasAsync(tail, new CancellationToken(true)).GetAwaiter().GetResult(); throw new Exception("ignored cancellation"); }
        catch (OperationCanceledException) { check(tail.Position == 0, "cancelled canvas read consumes no bytes"); }
        try { DesktopWire.ReadCanvasAsync(tail, default).GetAwaiter().GetResult(); throw new Exception("accepted truncated canvas"); }
        catch (EndOfStreamException) { check(true, "a partial canvas cannot start capture"); }
    }

    private sealed class HeldResize : MemoryStream
    {
        internal readonly TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Writes;
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            Write(buffer, offset, count);
            return ++Writes == 2 ? Release.Task : Task.CompletedTask;
        }
    }

    private static void CheckResize(DesktopWire wire, Action<bool, string> check)
    {
        using var stream = new HeldResize();
        var frame = new ArraySegment<byte>(new byte[] { 0, 0, 0, 0, 0, 0, 1, 5, 1 }, 4, 5);
        wire.FrameAsync(stream, frame, default).GetAwaiter().GetResult();
        var ack = wire.ResizeAsync(stream, 2160, 4096, default);
        var pong = wire.PongAsync(stream, new byte[] { 0, 1, 2, 3, 4 }, default);
        bool blocked = !ack.IsCompleted && !pong.IsCompleted && stream.Writes == 2 && stream.Length == 17;
        stream.Release.SetResult(true);
        Task.WhenAll(ack, pong).GetAwaiter().GetResult();
        check(blocked && stream.Writes == 3 && stream.ToArray().SequenceEqual(new byte[] {
            0, 0, 0, 5, 0, 0, 1, 5, 1, 255, 255, 255, 255, 8, 112, 16, 0, 0, 0, 0, 0, 1, 2, 3, 4 }),
            "resize is one big-endian write between a frame and a heartbeat and holds the shared writer");
        foreach (var (width, height) in new[] { (0, 0), (1279, 720), (1280, 721), (4098, 720), (1280, 4098), (3000, 3000) })
        {
            try { wire.ResizeAsync(stream, width, height, default).GetAwaiter().GetResult(); throw new Exception("accepted invalid size"); }
            catch (InvalidDataException) { check(stream.Writes == 3, $"invalid resize {width}x{height} emits no bytes"); }
        }
    }
}
