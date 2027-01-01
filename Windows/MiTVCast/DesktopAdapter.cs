using System.Runtime.InteropServices;

namespace MiTVCast;

// ddagrab without an explicit device uses the default D3D11 adapter and
// EnumOutputs(0). Never search for a different matching output on its behalf.
internal sealed class DesktopAdapter
{
    public bool CanDuplicate { get; }
    public int[] Vendors { get; }

    private DesktopAdapter(bool canDuplicate, int[] vendors)
    {
        CanDuplicate = canDuplicate;
        Vendors = vendors;
    }

    public static DesktopAdapter Inspect(int screenWidth, int screenHeight)
    {
        var cards = new List<(Adapter Card, List<Output> Outputs)>();
        var factory = IntPtr.Zero;
        var primary = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var monitor = IntPtr.Zero;
        long defaultAdapter = 0;
        int displays = 0;
        try
        {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT && IntPtr.Size == 8)
            {
                var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
                if (CreateDXGIFactory1(ref iid, out factory) == 0 && factory != IntPtr.Zero)
                {
                    ReadAdapters(factory, cards);
                    monitor = MonitorFromPoint(System.Drawing.Point.Empty, 0);
                    if (monitor != IntPtr.Zero && GetMonitorInfoW(monitor, ref primary) &&
                        MatchesMode(primary, screenWidth, screenHeight))
                    {
                        defaultAdapter = DefaultAdapter();
                        int count = GetSystemMetrics(80); // SM_CMONITORS
                        // Cloned targets can share a single HMONITOR. Require one
                        // active display path per screen and a current DXGI factory.
                        if (GetDisplayConfigBufferSizes(2, out uint paths, out _) == 0 &&
                            paths == count && Method<IsCurrent>(factory, 13)(factory) != 0)
                            displays = count;
                    }
                }
            }
        }
        catch (Exception)
        {
            // A missing API, device reset or incomplete enumeration rules out
            // duplication. Keep any hardware vendors already identified for GDI.
            displays = 0;
        }
        finally { Release(factory); }
        return Select(cards, defaultAdapter, monitor, primary.Device, screenWidth, screenHeight, displays);
    }

    internal static DesktopAdapter Select(List<(Adapter Card, List<Output> Outputs)> cards,
        long defaultAdapter, IntPtr monitor, string? device, int width, int height, int displays)
    {
        var vendors = new List<int>();
        bool eligible = displays > 0 && width > 0 && height > 0 &&
            defaultAdapter != 0 && monitor != IntPtr.Zero && !string.IsNullOrWhiteSpace(device);
        int attached = 0;
        bool matched = false;
        for (int i = 0; i < cards.Count; ++i)
        {
            var (card, outputs) = cards[i];
            // DXGI_ADAPTER_FLAG_REMOTE / SOFTWARE and unknown adapters.
            bool hardware = card.Flags == 0 && card.Vendor is > 0 and < 0xffff;
            if (hardware && !vendors.Contains(card.Vendor)) vendors.Add(card.Vendor);
            for (int j = 0; j < outputs.Count; ++j)
            {
                var output = outputs[j];
                if (output.Attached == 0) continue;
                ++attached;
                // A different process may have a different GPU preference.
                // Allow extended screens on this GPU but never a second GPU
                // with its own attached output zero.
                if (i != 0 || output.Monitor == IntPtr.Zero || string.IsNullOrWhiteSpace(output.Device))
                    eligible = false;
                bool sameMonitor = output.Monitor == monitor;
                bool sameName = string.Equals(output.Device, device, StringComparison.OrdinalIgnoreCase);
                if (sameMonitor && sameName && monitor != IntPtr.Zero && hardware)
                {
                    vendors.Remove(card.Vendor);
                    vendors.Insert(0, card.Vendor);
                }
                if (i == 0 && j == 0)
                    matched = hardware && card.Luid == defaultAdapter && sameMonitor && sameName &&
                        output.Rotation == 1 && output.Left == 0 && output.Top == 0 &&
                        output.Right == width && output.Bottom == height;
                else if (sameMonitor || sameName ||
                    (output.Left < width && output.Right > 0 && output.Top < height && output.Bottom > 0))
                    eligible = false;
            }
        }
        return new DesktopAdapter(eligible && matched && attached == displays, vendors.ToArray());
    }

    private static bool MatchesMode(MonitorInfo info, int width, int height)
    {
        if ((info.Flags & 1) == 0 || string.IsNullOrWhiteSpace(info.Device) ||
            info.Left != 0 || info.Top != 0 || info.Right != width || info.Bottom != height)
            return false;
        var mode = new DisplayMode { Size = (ushort)Marshal.SizeOf<DisplayMode>() };
        return EnumDisplaySettingsW(info.Device, -1, ref mode) && mode.Orientation == 0 &&
            mode.X == 0 && mode.Y == 0 && mode.Width == width && mode.Height == height;
    }

    private static void ReadAdapters(IntPtr factory, List<(Adapter, List<Output>)> cards)
    {
        Enumerate(factory, 12, adapter => // IDXGIFactory1::EnumAdapters1
        {
            if (Method<ReadAdapter>(adapter, 10)(adapter, out var card) != 0) // GetDesc1
                throw new InvalidOperationException();
            var outputs = new List<Output>();
            cards.Add((card, outputs));
            Enumerate(adapter, 7, output => // IDXGIAdapter::EnumOutputs
            {
                if (Method<ReadOutput>(output, 7)(output, out var desc) != 0) // GetDesc
                    throw new InvalidOperationException();
                outputs.Add(desc);
            });
        });
    }

    private static void Enumerate(IntPtr owner, int slot, Action<IntPtr> read)
    {
        var next = Method<Next>(owner, slot);
        for (uint i = 0; i < 64; ++i)
        {
            int hr = next(owner, i, out var item);
            try
            {
                if (hr == unchecked((int)0x887a0002)) return; // DXGI_ERROR_NOT_FOUND
                if (hr != 0 || item == IntPtr.Zero) throw new InvalidOperationException();
                read(item);
            }
            finally { Release(item); }
        }
        throw new InvalidOperationException();
    }

    // Use the same hardware driver, VIDEO_SUPPORT flag and SDK version as
    // FFmpeg's hwcontext_d3d11va, then compare adapter LUIDs across factories.
    private static long DefaultAdapter()
    {
        IntPtr device = IntPtr.Zero, dxgi = IntPtr.Zero, adapter = IntPtr.Zero;
        try
        {
            var iid = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c"); // IDXGIDevice
            if (D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0x800, IntPtr.Zero, 0, 7,
                    out device, IntPtr.Zero, IntPtr.Zero) != 0 || device == IntPtr.Zero ||
                Marshal.QueryInterface(device, ref iid, out dxgi) != 0 || dxgi == IntPtr.Zero ||
                Method<GetAdapter>(dxgi, 7)(dxgi, out adapter) != 0 || adapter == IntPtr.Zero ||
                Method<ReadAdapter>(adapter, 8)(adapter, out var card) != 0) // GetDesc
                return 0;
            return card.Luid;
        }
        finally { Release(adapter); Release(dxgi); Release(device); }
    }

    private static void Release(IntPtr ptr)
    {
        if (ptr != IntPtr.Zero) Marshal.Release(ptr);
    }

    private static T Method<T>(IntPtr instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Next(IntPtr self, uint index, out IntPtr item);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReadAdapter(IntPtr self, out Adapter card);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReadOutput(IntPtr self, out Output output);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int IsCurrent(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetAdapter(IntPtr self, out IntPtr adapter);

    // x64 DXGI_ADAPTER_DESC1. DXGI_ADAPTER_DESC shares the prefix through Luid.
    [StructLayout(LayoutKind.Explicit, Size = 312)]
    internal struct Adapter
    {
        [FieldOffset(256)] public int Vendor;
        [FieldOffset(296)] public long Luid;
        [FieldOffset(304)] public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct Output
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string? Device;
        public int Left, Top, Right, Bottom, Attached, Rotation;
        public IntPtr Monitor;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size, Left, Top, Right, Bottom, WorkLeft, WorkTop, WorkRight, WorkBottom, Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string? Device;
    }

    [StructLayout(LayoutKind.Explicit, Size = 220)]
    private struct DisplayMode
    {
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(76)] public int X;
        [FieldOffset(80)] public int Y;
        [FieldOffset(84)] public int Orientation;
        [FieldOffset(172)] public int Width;
        [FieldOffset(176)] public int Height;
    }

    [DllImport("dxgi.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr factory);
    [DllImport("d3d11.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3D11CreateDevice(IntPtr adapter, int driver, IntPtr software, uint flags,
        IntPtr levels, uint count, uint sdk, out IntPtr device, IntPtr featureLevel, IntPtr immediateContext);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr MonitorFromPoint(System.Drawing.Point point, uint flags);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string? device, int mode, ref DisplayMode settings);
}
