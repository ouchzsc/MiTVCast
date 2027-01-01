using System.Runtime.InteropServices;
using Adapter = MiTVCast.DesktopAdapter.Adapter;
using Output = MiTVCast.DesktopAdapter.Output;

namespace MiTVCast.Tests;

internal static class DesktopAdapterTests
{
    public static void Run(Action<bool, string> check)
    {
        check(Marshal.SizeOf<Adapter>() == 312 && Marshal.SizeOf<Output>() == 96 &&
            Marshal.OffsetOf<Output>(nameof(Output.Monitor)).ToInt32() == 88,
            "x64 DXGI adapter and output layouts");

        var intel = new Adapter { Vendor = 0x8086, Luid = 21 };
        var nvidia = new Adapter { Vendor = 0x10de, Luid = 22 };
        var amd = new Adapter { Vendor = 0x1002, Luid = 23 };
        var primary = new Output
        {
            Device = @"\\.\DISPLAY1", Monitor = new IntPtr(1), Attached = 1, Rotation = 1,
            Right = 1920, Bottom = 1080
        };
        var other = primary with { Device = @"\\.\DISPLAY2", Monitor = new IntPtr(2), Left = -1920, Right = 0 };

        DesktopAdapter Probe(int count, params (Adapter card, List<Output> outputs)[] cards) =>
            DesktopAdapter.Select(cards.ToList(), intel.Luid, primary.Monitor, primary.Device, 1920, 1080, count);
        bool Accepts(Output first) => Probe(1, (intel, new() { first })).CanDuplicate;

        check(Accepts(primary) && Accepts(primary with { Device = @"\\.\display1" }),
            "Default adapter and output zero identify the primary in physical pixels");
        check(!Accepts(primary with { Device = other.Device }) && !Accepts(primary with { Monitor = other.Monitor }) &&
            !Accepts(primary with { Attached = 0 }), "Name, HMONITOR and attachment must all match");
        check(!Accepts(primary with { Left = 1 }) && !Accepts(primary with { Top = -1 }) &&
            !Accepts(primary with { Right = 1280 }) && !Accepts(primary with { Bottom = 720 }),
            "Scaled or offset desktop coordinates reject duplication");
        check(!Accepts(primary with { Rotation = 0 }) && !Accepts(primary with { Rotation = 2 }) &&
            !Accepts(primary with { Rotation = 3 }) && !Accepts(primary with { Rotation = 4 }),
            "Unspecified and rotated outputs reject duplication, including 180 degrees");
        check(Probe(2, (intel, new() { primary, other })).CanDuplicate &&
            !Probe(2, (intel, new() { other, primary })).CanDuplicate &&
            !Probe(1, (intel, new() { other with { Attached = 0 }, primary })).CanDuplicate,
            "An extended desktop must keep the primary on output zero");
        check(!Probe(0, (intel, new() { primary })).CanDuplicate &&
            !Probe(2, (intel, new() { primary })).CanDuplicate &&
            !Probe(2, (intel, new() { primary, other with { Left = 0, Right = 1920 } })).CanDuplicate &&
            !Probe(2, (intel, new() { primary, other with { Monitor = primary.Monitor } })).CanDuplicate &&
            !Probe(2, (intel, new() { primary, other with { Device = primary.Device } })).CanDuplicate,
            "Cloned, ambiguous or changed topology rejects duplication");
        check(!Probe(1, (nvidia, new() { primary })).CanDuplicate &&
            !Probe(2, (intel, new() { primary }), (nvidia, new() { other })).CanDuplicate,
            "Changed D3D11 default adapter or outputs on another GPU reject duplication");

        var hybrid = Probe(1, (intel, new() { primary }), (nvidia, new()), (amd, new()),
            (amd with { Luid = 24 }, new()), (new Adapter { Vendor = 0x1414, Flags = 2 }, new()));
        check(hybrid.CanDuplicate && hybrid.Vendors.SequenceEqual(new[] { 0x8086, 0x10de, 0x1002 }),
            "Headless hardware remains available for encoding, with no duplicate or software vendors");
        var fallback = Probe(1, (intel, new()), (nvidia, new() { primary }));
        check(!fallback.CanDuplicate && fallback.Vendors.SequenceEqual(new[] { 0x10de, 0x8086 }),
            "Primary GPU is first for encoding even when capture requires GDI");
        check(!Probe(1, (intel with { Flags = 2 }, new() { primary })).CanDuplicate &&
            !Probe(1, (intel with { Flags = 1 }, new() { primary })).CanDuplicate &&
            !Probe(1, (intel with { Vendor = 0 }, new() { primary })).CanDuplicate &&
            !Probe(0).CanDuplicate && Probe(0).Vendors.Length == 0,
            "Unknown, software, remote or missing adapters safely disable duplication");
    }
}
