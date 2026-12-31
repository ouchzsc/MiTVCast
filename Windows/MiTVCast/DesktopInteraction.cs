using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace MiTVCast;

// Only constructed for a live, visible sharing session. All events are applied
// on the UI dispatcher so that local Stop always precedes any queued input.
internal sealed class DesktopInteraction : IDisposable
{
    private readonly int width, height;
    private readonly Dictionary<byte, bool> keys = new();
    private readonly HashSet<byte> buttons = new();
    private bool closed;

    public DesktopInteraction(int width, int height) { this.width = width; this.height = height; }

    // The Windows target is x64. INPUT is 40 bytes including the union's
    // alignment padding. Only mouse and physical keyboard fields are used.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Event
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public int X;
        [FieldOffset(12)] public int Y;
        [FieldOffset(16)] public int Delta;
        [FieldOffset(20)] public uint MouseFlags;
        [FieldOffset(8)] public ushort Key;
        [FieldOffset(12)] public uint KeyFlags;
    }

    [DllImport("user32.dll")]
    private static extern uint SendInput(uint count, ref Event input, int size);
    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("user32.dll")]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr desktop, int index, StringBuilder info, int size, out int needed);

    internal static bool OnConsole(int sessionId)
    {
        if (!Environment.UserInteractive || WTSGetActiveConsoleSessionId() != sessionId) return false;
        var desk = OpenInputDesktop(0, false, 1); // DESKTOP_READOBJECTS
        if (desk == IntPtr.Zero) return false;
        try
        {
            var name = new StringBuilder(128);
            return GetUserObjectInformation(desk, 2, name, name.Capacity * 2, out _) &&
                name.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(desk); }
    }

    private static bool Send(Event e) => SendInput(1, ref e, Marshal.SizeOf<Event>()) == 1;
    private static Event Button(byte button, bool down) => new()
    {
        MouseFlags = (button switch { 1 => 2u, 2 => 32u, 3 => 8u, _ => throw new InvalidDataException() }) << (down ? 0 : 1)
    };
    private static Event Key(byte key, bool down, bool extended) => new()
    {
        Type = 1, Key = key, KeyFlags = (extended ? 1u : 0u) | (down ? 0u : 2u)
    };

    internal static bool Valid(byte[] p, int width, int height) => p.Length == 5 && p[0] switch
    {
        1 => (p[1] * 256 + p[2]) < width && (p[3] * 256 + p[4]) < height,
        2 => p[1] is >= 1 and <= 3 && p[2] <= 1 && p[3] == 0 && p[4] == 0,
        3 => true,
        4 => (p[1] is 8 or 9 or 13 or 27 or >= 32 and <= 40 or 45 or 46 or >= 48 and <= 57 or
            >= 65 and <= 90 or >= 96 and <= 107 or >= 109 and <= 123 or 160 or 162 or 164 or
            >= 186 and <= 192 or >= 219 and <= 222) && p[2] <= 1 && p[3] is 0 or 16 && p[4] == 0,
        _ => false
    };

    internal void Apply(byte[] p)
    {
        if (closed || !Valid(p, width, height)) throw new InvalidDataException("输入事件无效。");
        byte code = p[1];
        bool down = p[2] == 1;
        int a = p[1] * 256 + p[2], b = p[3] * 256 + p[4];
        switch (p[0])
        {
            case 1:
                Send(new Event { X = a * 65535 / (width - 1), Y = b * 65535 / (height - 1), MouseFlags = 0x8001 });
                break;
            case 2:
                if (down && !buttons.Contains(code) && Send(Button(code, true))) buttons.Add(code);
                if (!down && buttons.Contains(code) && Send(Button(code, false))) buttons.Remove(code);
                break;
            case 3:
                if (a != 0) Send(new Event { Delta = unchecked((short)a), MouseFlags = 0x0800 });
                if (b != 0) Send(new Event { Delta = unchecked((short)b), MouseFlags = 0x1000 });
                break;
            case 4:
                if (down && Send(Key(code, true, p[3] == 16))) keys[code] = p[3] == 16;
                if (!down && keys.TryGetValue(code, out var extended) && Send(Key(code, false, extended)))
                    keys.Remove(code);
                break;
        }
    }

    public void Dispose()
    {
        if (closed) return;
        closed = true;
        foreach (var button in buttons) Send(Button(button, false));
        foreach (var key in keys) Send(Key(key.Key, false, key.Value));
        keys.Clear();
        buttons.Clear();
    }
}
