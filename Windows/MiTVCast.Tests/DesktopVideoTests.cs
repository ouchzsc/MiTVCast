using System.IO;

namespace MiTVCast.Tests;

internal static class DesktopVideoTests
{
    public static void Run(Action<bool, string> check)
    {
        check(DesktopVideo.Fit(3840, 2160, 1920, 1080, 60) == (1920, 1080), "Desktop 4K downscales to 1080p");
        check(DesktopVideo.Fit(3440, 1440, 1920, 1080, 30) == (1920, 804), "Desktop ultrawide retains aspect");
        check(DesktopVideo.Fit(1080, 1920, 1920, 1080, 30) == (608, 1080), "Desktop portrait retains aspect");
        check(DesktopVideo.Fit(1025, 769, 1920, 1080, 30) == (1024, 768), "Desktop does not upscale odd dimensions");
        check(DesktopVideo.Fit(1600, 1200, 1280, 720, 30) == (960, 720), "Desktop 4:3 fits 720p");
        check(DesktopVideo.Fit(3840, 2160, 2560, 1440, 30) == (2560, 1440) &&
              DesktopVideo.Fit(7680, 4320, 3840, 2160, 30) == (3840, 2160) &&
              DesktopVideo.Fit(1920, 1080, 3840, 2160, 30) == (1920, 1080),
              "1440p and 4K fit a larger desktop and never upscale");
        check(DesktopVideo.Fit(5120, 1440, 3840, 2160, 30) == (3840, 1080) &&
              DesktopVideo.Fit(2160, 3840, 2560, 1440, 30) == (810, 1440),
              "fixed presets retain aspect on ultrawide and rotated screens");
        check(DesktopVideo.Fit(3440, 1440, 0, 0, 30) == (3440, 1440) &&
              DesktopVideo.Fit(2160, 3840, 0, 0, 30) == (2160, 3840) &&
              DesktopVideo.Fit(3001, 2001, 0, 0, 30) == (3000, 2000),
              "native keeps primary pixels with even dimensions");
        check(DesktopVideo.Fit(4096, 2160, 0, 0, 30) == (4096, 2160) &&
              DesktopVideo.Fit(2160, 4096, 0, 0, 30) == (2160, 4096) &&
              DesktopVideo.Fit(3200, 2700, 0, 0, 30) == (3200, 2700),
              "native accepts both orientations and non-16:9 screens within the pixel budget");
        check(DesktopVideo.Fit(4097, 1080, 0, 0, 30) == (0, 0) &&
              DesktopVideo.Fit(1080, 4097, 0, 0, 30) == (0, 0) &&
              DesktopVideo.Fit(4096, 2161, 0, 0, 30) == (0, 0) &&
              DesktopVideo.Fit(3000, 3000, 0, 0, 30) == (0, 0) &&
              DesktopVideo.Fit(7680, 4320, 0, 0, 30) == (0, 0),
              "native refuses oversized originals before rounding instead of scaling them");
        foreach (var size in new[] { (2560, 1440), (3840, 2160), (0, 0) })
        {
            try { DesktopVideo.Fit(3840, 2160, size.Item1, size.Item2, 60); throw new Exception("Invalid 60 fps preset"); }
            catch (ArgumentOutOfRangeException) { check(true, $"Reject 60 fps for {size}"); }
        }
        try { DesktopVideo.Fit(1920, 1080, 3840, 2160, 120); throw new Exception("Invalid desktop quality accepted"); }
        catch (ArgumentOutOfRangeException) { check(true, "Only predefined desktop presets"); }

        var command = DesktopEncoding.Arguments(2560, 1440, 1280, 720, 30, false, DesktopCodec.X264);
        check(command.Contains("-offset_x 0 -offset_y 0 -video_size 2560x1440 -i desktop") &&
              command.Contains("-xerror") && command.Contains("-nostdin") && command.Contains("aud=1:repeat-headers=1") &&
              command.EndsWith("-flush_packets 1 -f h264 pipe:1", StringComparison.Ordinal),
              "Primary screen only, Annex B pipe, exit on broken output");

        byte[] aud = { 0, 0, 0, 1, 9, 0x10 };
        byte[] smallAud = { 0, 0, 1, 9, 0x30 };
        byte[] sps = { 0, 0, 0, 1, 0x67, 0x42, 0x80 };
        byte[] pps = { 0, 0, 0, 1, 0x68, 0xba };
        byte[] idr = { 0, 0, 1, 0x65, 0x12, 0, 0, 3, 1, 9, 0x80 };
        byte[] delta = { 0, 0, 1, 0x41, 0x31 };
        byte[] key = Join(aud, sps, pps, idr, idr);
        byte[] predicted = Join(smallAud, delta, delta);
        byte[] stream = Join(key, predicted, key, aud);

        for (int chunk = 1; chunk <= stream.Length; chunk++)
        {
            var parser = new DesktopVideo.AccessUnits();
            var frames = new List<byte[]>();
            for (int start = 0; start < stream.Length; start += chunk)
            {
                var bytes = stream.Skip(start).Take(chunk).ToArray();
                frames.AddRange(parser.Push(bytes, bytes.Length));
            }
            if (frames.Count != 3 || !frames[0].SequenceEqual(key) || !frames[1].SequenceEqual(predicted) ||
                !frames[2].SequenceEqual(key)) throw new Exception("Invalid desktop frame at chunk size " + chunk);
        }
        check(true, "Split AUDs, multiple slices, escaped start code and partial tail");
        Reject(check, "Reject non-IDR first frame", predicted, aud);
        Reject(check, "Reject missing SPS", aud, pps, idr, aud);
        Reject(check, "Reject missing PPS on later keyframe", key, aud, sps, idr, aud);
        Reject(check, "Reject mixed slices", aud, sps, pps, idr, delta, aud);
        Reject(check, "Reject empty frame", aud, aud);
        Reject(check, "Reject data before AUD", sps, pps, idr, aud);

        var driverOutput = Join(key, predicted, smallAud, idr, aud);
        var recovered = new DesktopVideo.AccessUnits().Push(driverOutput, driverOutput.Length).ToArray();
        check(recovered.Length == 3 && recovered[2].SequenceEqual(Join(smallAud, sps, pps, idr)),
            "hardware IDR without repeated headers uses the last complete SPS/PPS pair");
        var tagged = DesktopVideo.Describe(key, DesktopCodec.Nvenc, true);
        check(tagged.Length == key.Length + 26 &&
            tagged.Take(aud.Length).SequenceEqual(aud) &&
            tagged.Skip(aud.Length + 7).Take(16).SequenceEqual(System.Text.Encoding.ASCII.GetBytes("MiTVCastEncoder1")) &&
            tagged.Skip(aud.Length + 23).Take(3).SequenceEqual(new byte[] { 1, 1, 128 }) &&
            tagged.Skip(aud.Length + 26).SequenceEqual(key.Skip(aud.Length)), "inline SEI describes the selected GPU without changing slices");
        var direct = DesktopVideo.Plans(new[] { 0x10de, 0x8086, 0x10de }, true, true).ToArray();
        check(direct[0] == (DesktopCodec.Nvenc, true, false) && direct[1] == (DesktopCodec.Nvenc, true, true) &&
              direct[2] == (DesktopCodec.Qsv, true, true) && direct.Last() == (DesktopCodec.X264, false, false) &&
              direct.Distinct().Count() == direct.Length, "try native D3D11, memory conversion, secondary GPU and software");
        check(DesktopVideo.Plans(new[] { 0x1002 }, false, true).SequenceEqual(new[]
            { (DesktopCodec.Amf, false, false), (DesktopCodec.X264, false, false) }), "GDI only if output selection is ambiguous");
        check(DesktopVideo.Plans(new[] { 0x10de }, true, false).First() == (DesktopCodec.Nvenc, true, true) &&
              DesktopVideo.Plans(new[] { 0x8086 }, true, true).First() == (DesktopCodec.Qsv, true, true) &&
              DesktopVideo.Plans(Array.Empty<int>(), false, false).Count() == 4, "fallback for resize and unavailable enumeration");

        var parserAtLimit = new DesktopVideo.AccessUnits();
        var padding = new byte[DesktopVideo.AccessUnits.Limit - key.Length];
        padding[padding.Length - 1] = 0x80;
        check(!parserAtLimit.Push(key, key.Length).Any() && !parserAtLimit.Push(padding, padding.Length).Any() &&
              parserAtLimit.Push(aud, aud.Length).Single().Length == DesktopVideo.AccessUnits.Limit,
              "Allow exactly 8 MiB plus partial next AUD");
        var block = new byte[65536];
        try
        {
            var parser = new DesktopVideo.AccessUnits();
            for (int i = 0; i <= DesktopVideo.AccessUnits.Limit / block.Length; i++)
                _ = parser.Push(block, block.Length).ToArray();
            throw new Exception("Desktop stream without AUD grew unbounded");
        }
        catch (InvalidDataException) { check(true, "Reject unbounded data without AUD"); }
    }

    private static byte[] Join(params byte[][] parts) => parts.SelectMany(part => part).ToArray();

    private static void Reject(Action<bool, string> check, string name, params byte[][] parts)
    {
        byte[] data = Join(parts);
        try { _ = new DesktopVideo.AccessUnits().Push(data, data.Length).ToArray(); throw new Exception(name); }
        catch (InvalidDataException) { check(true, name); }
    }
}
