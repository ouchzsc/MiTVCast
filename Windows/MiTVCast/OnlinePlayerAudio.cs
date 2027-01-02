using System.IO;
using System.Runtime.InteropServices;

namespace MiTVCast;

// One decoder thread owns the device and its small queue. Leaving the player
// cancels that thread; it resets and releases its own output, never system audio.
internal sealed class OnlinePlayerAudio : IDisposable
{
    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct Format
    {
        internal ushort Tag, Channels;
        internal uint Rate, BytesPerSecond;
        internal ushort Block, Bits, Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        internal IntPtr Data;
        internal uint Length, Recorded;
        internal IntPtr User;
        internal uint Flags, Loops;
        internal IntPtr Next, Reserved;
    }

    [DllImport("winmm.dll")] private static extern int waveOutOpen(out IntPtr handle, int id, ref Format format, IntPtr callback, IntPtr context, int flags);
    [DllImport("winmm.dll")] private static extern int waveOutPrepareHeader(IntPtr handle, IntPtr header, int size);
    [DllImport("winmm.dll")] private static extern int waveOutWrite(IntPtr handle, IntPtr header, int size);
    [DllImport("winmm.dll")] private static extern int waveOutUnprepareHeader(IntPtr handle, IntPtr header, int size);
    [DllImport("winmm.dll")] private static extern int waveOutPause(IntPtr handle);
    [DllImport("winmm.dll")] private static extern int waveOutRestart(IntPtr handle);
    [DllImport("winmm.dll")] private static extern int waveOutReset(IntPtr handle);
    [DllImport("winmm.dll")] private static extern int waveOutClose(IntPtr handle);

    private static readonly int HeaderSize = Marshal.SizeOf<Header>();
    private readonly Queue<(IntPtr header, int count)> queue = new();
    private IntPtr device;
    private int queued;
    private bool unavailable;

    private void Reap()
    {
        while (queue.Count > 0)
        {
            var (header, count) = queue.Peek();
            int result = waveOutUnprepareHeader(device, header, HeaderSize);
            if (result == 33) break; // WAVERR_STILLPLAYING
            if (result != 0) throw new IOException();
            Marshal.FreeHGlobal(header);
            queue.Dequeue();
            queued -= count;
        }
    }

    internal int Queued { get { Reap(); return queued; } }

    internal void Pause(bool value)
    {
        if (device != IntPtr.Zero && (value ? waveOutPause(device) : waveOutRestart(device)) != 0)
            throw new IOException();
    }

    internal static void Adjust(byte[] bytes, int count, int volume)
    {
        if (volume >= 100) return;
        for (int i = 0; i < count; i += 2)
        {
            int sample = unchecked((short)(bytes[i] | (bytes[i + 1] << 8))) * volume / 100;
            bytes[i] = unchecked((byte)sample);
            bytes[i + 1] = unchecked((byte)(sample >> 8));
        }
    }

    internal bool Play(byte[] bytes, int count, int volume)
    {
        if (unavailable) return false;
        if (device == IntPtr.Zero)
        {
            var fmt = new Format { Tag = 1, Channels = 2, Rate = 48000,
                BytesPerSecond = OnlinePlayerDecoder.BytesPerSecond, Block = 4, Bits = 16 };
            if (waveOutOpen(out IntPtr handle, -1, ref fmt, IntPtr.Zero, IntPtr.Zero, 0) != 0)
            {
                unavailable = true;
                return false;
            }
            device = handle;
        }
        Adjust(bytes, count, volume);
        var block = Marshal.AllocHGlobal(HeaderSize + count);
        var header = new Header { Data = block + HeaderSize, Length = (uint)count };
        Marshal.StructureToPtr(header, block, false);
        Marshal.Copy(bytes, 0, header.Data, count);
        if (waveOutPrepareHeader(device, block, HeaderSize) != 0)
        {
            Marshal.FreeHGlobal(block);
            throw new IOException();
        }
        queue.Enqueue((block, count));
        queued += count;
        if (waveOutWrite(device, block, HeaderSize) != 0) throw new IOException();
        return true;
    }

    public void Dispose()
    {
        if (device == IntPtr.Zero) return;
        waveOutReset(device);
        try { Reap(); }
        finally { waveOutClose(device); device = IntPtr.Zero; }
    }
}
