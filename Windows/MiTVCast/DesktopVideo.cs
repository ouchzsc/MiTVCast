using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.IO;
using System.Runtime.InteropServices;

namespace MiTVCast;

// One locally approved, visibly indicated sharing session. Constructing this
// object queries the display mode only. The session owner calls RunAsync once
// after approval and cancels it whenever sharing must stop.
internal sealed class DesktopVideo : IDisposable
{
    private readonly object gate = new();
    private readonly (IntPtr monitor, int width, int height, int orientation) screen;
    private readonly int fps;
    private readonly (int width, int height) fixedSize;
    private readonly DesktopResize? resize;
    private CancellationTokenSource? active;
    private bool started, disposed;

    public int ScreenWidth => screen.width;
    public int ScreenHeight => screen.height;
    public int Width => (resize?.Size ?? fixedSize).width;
    public int Height => (resize?.Size ?? fixedSize).height;

    public DesktopVideo(int maxWidth, int maxHeight, int fps)
    {
        screen = Primary();
        fixedSize = Fit(ScreenWidth, ScreenHeight, maxWidth, maxHeight, fps);
        this.fps = fps;
    }

    internal DesktopVideo((int width, int height) canvas, Func<int, int, CancellationToken, Task> acknowledge)
    {
        screen = Primary();
        fps = DesktopQuality.Automatic.fps;
        resize = new DesktopResize(ScreenWidth, ScreenHeight, canvas, acknowledge);
    }

    internal void RequestCanvas(byte[] packet)
    {
        if (resize == null) throw new InvalidDataException("固定画质不接受尺寸调整。");
        resize.Request(DesktopWire.ParseCanvas(packet));
    }

    // DEVMODEW fields used by EnumDisplaySettingsW. These dimensions are in
    // physical pixels, even when WPF coordinates use a different DPI scale.
    [StructLayout(LayoutKind.Explicit, Size = 220)]
    private struct DisplayMode
    {
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(84)] public int Orientation;
        [FieldOffset(172)] public int Width;
        [FieldOffset(176)] public int Height;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool EnumDisplaySettingsW(IntPtr device, int mode, ref DisplayMode settings);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(System.Drawing.Point point, uint flags);

    private static (IntPtr monitor, int width, int height, int orientation) Primary()
    {
        var monitor = MonitorFromPoint(System.Drawing.Point.Empty, 1); // primary starts at (0,0)
        var mode = new DisplayMode { Size = (ushort)Marshal.SizeOf<DisplayMode>() };
        if (monitor == IntPtr.Zero || !EnumDisplaySettingsW(IntPtr.Zero, -1, ref mode))
            throw new IOException("无法读取主屏幕，请确认已连接显示器。");
        return (monitor, mode.Width, mode.Height, mode.Orientation);
    }

    internal static (int width, int height) Fit(int width, int height, int maxWidth, int maxHeight, int fps)
    {
        if (!DesktopQuality.IsPreset(maxWidth, maxHeight, fps))
            throw new ArgumentOutOfRangeException(nameof(fps), "不支持该桌面画质。");
        if (maxWidth == 0 && maxHeight == 0)
        {
            // Reject an oversized source before rounding. Never silently scale native.
            return DesktopQuality.FitsFrame(width, height) ? (width & ~1, height & ~1) : (0, 0);
        }
        if (width < 2 || height < 2 || (long)width * height > 33554432)
            throw new IOException("主屏幕尺寸超出支持范围。");
        double scale = Math.Min(1, Math.Min((double)maxWidth / width, (double)maxHeight / height));
        int Even(int n) => Math.Min(n & ~1, (int)Math.Round(n * scale / 2) * 2);
        var size = (width: Even(width), height: Even(height));
        if (size.width < 2 || size.height < 2) throw new IOException("主屏幕比例异常。");
        return size;
    }

    // Vendor enumeration is a hint. A codec is selected only after its
    // process has produced a complete independently decodable access unit.
    internal static IEnumerable<(DesktopCodec codec, bool dxgi, bool download)> Plans(
        int[] vendors, bool duplicate, bool sameSize)
    {
        var codecs = new List<DesktopCodec>();
        foreach (int vendor in vendors)
        {
            var codec = vendor switch
            {
                0x10DE => DesktopCodec.Nvenc,
                0x8086 => DesktopCodec.Qsv,
                0x1002 => DesktopCodec.Amf,
                _ => DesktopCodec.X264
            };
            if (codec != DesktopCodec.X264 && !codecs.Contains(codec)) codecs.Add(codec);
        }
        if (codecs.Count == 0) codecs.AddRange(new[] { DesktopCodec.Nvenc, DesktopCodec.Qsv, DesktopCodec.Amf });
        if (duplicate)
        {
            foreach (var codec in codecs)
            {
                // For a second adapter or downscaling, bridge via CPU memory.
                if (sameSize && codec == DesktopCodec.Nvenc && codec == codecs[0])
                    yield return (codec, true, false);
                yield return (codec, true, true);
            }
        }
        foreach (var codec in codecs) yield return (codec, false, false);
        if (duplicate) yield return (DesktopCodec.X264, true, true);
        yield return (DesktopCodec.X264, false, false);
    }

    // Optional H.264 user_data_unregistered SEI. Existing clients discard
    // type 6 NALs; current clients show which path actually produced video.
    internal static ArraySegment<byte> Describe(ArraySegment<byte> frame, DesktopCodec codec, bool dxgi)
    {
        var bytes = frame.Array!;
        int start = frame.Offset;
        int end = frame.Count >= 6 && bytes[start + 2] == 1 ? 5 : 6;
        if (frame.Count <= end || frame.Count > AccessUnits.Limit - 26 ||
            bytes[start + end - 2] != 9 || bytes[start + end] != 0)
            return frame;
        byte encoder = codec switch
        {
            DesktopCodec.Nvenc => 1, DesktopCodec.Qsv => 2, DesktopCodec.Amf => 3,
            DesktopCodec.X264 => 4, _ => throw new ArgumentException(nameof(codec))
        };
        var tag = new byte[] { 0, 0, 0, 1, 6, 5, 18 }.Concat(Encoding.ASCII.GetBytes("MiTVCastEncoder1"))
            .Concat(new byte[] { dxgi ? (byte)1 : (byte)2, encoder, 128 }).ToArray();
        const int header = DesktopWire.HeaderSize;
        var result = new byte[header + frame.Count + tag.Length];
        Buffer.BlockCopy(bytes, start, result, header, end);
        Buffer.BlockCopy(tag, 0, result, header + end, tag.Length);
        Buffer.BlockCopy(bytes, start + end, result, header + end + tag.Length, frame.Count - end);
        return new ArraySegment<byte>(result, header, frame.Count + tag.Length);
    }

    public async Task RunAsync(Func<ArraySegment<byte>, Task> submit, CancellationToken token)
    {
        if (submit == null) throw new ArgumentNullException(nameof(submit));
        using var stop = new CancellationTokenSource();
        lock (gate)
        {
            if (disposed) throw new ObjectDisposedException(nameof(DesktopVideo));
            if (started) throw new InvalidOperationException("请重新申请桌面共享。");
            started = true;
            active = stop;
        }
        try
        {
            await Task.Run(() => CaptureAsync(submit, token, stop.Token), token).ConfigureAwait(false);
        }
        finally { lock (gate) active = null; }
    }

    private void CheckDisplay()
    {
        if (Primary() != screen) throw new InvalidOperationException("主屏幕已变化，桌面共享已停止。请重新连接。");
    }

    private async Task CaptureAsync(Func<ArraySegment<byte>, Task> submit, CancellationToken external, CancellationToken stopped)
    {
        external.ThrowIfCancellationRequested();
        stopped.ThrowIfCancellationRequested();
        var tool = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe");
        if (!File.Exists(tool) || (File.GetAttributes(tool) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("桌面共享需要安装带 FFmpeg 的 MiTVCast 完整版。");
        using var executable = new FileStream(tool, FileMode.Open, FileAccess.Read, FileShare.Read);
        // The old process and parser are completely retired before the next
        // size starts. Keep the original monitor identity for all restarts.
        while (true)
        {
            external.ThrowIfCancellationRequested();
            stopped.ThrowIfCancellationRequested();
            CheckDisplay();
            await CaptureSizeAsync(tool, submit, external, stopped).ConfigureAwait(false);
            if (resize == null) return;
        }
    }

    private async Task CaptureSizeAsync(string tool, Func<ArraySegment<byte>, Task> submit,
        CancellationToken external, CancellationToken stopped)
    {
        var clock = Stopwatch.StartNew();
        var adapter = DesktopAdapter.Inspect(ScreenWidth, ScreenHeight);
        var plans = Plans(adapter.Vendors, adapter.CanDuplicate, Width == ScreenWidth && Height == ScreenHeight);
        foreach (var plan in plans)
        {
            external.ThrowIfCancellationRequested();
            stopped.ThrowIfCancellationRequested();
            CheckDisplay();
            bool final = !plan.dxgi && plan.codec == DesktopCodec.X264;
            // Reserve time for the known-compatible path before Mac's frame timeout.
            if (!final && clock.ElapsedMilliseconds >= 5500) continue;
            string args = DesktopEncoding.Arguments(ScreenWidth, ScreenHeight, Width, Height, fps,
                plan.dxgi, plan.codec, plan.download);
            bool streaming = false;
            Task Forward(ArraySegment<byte> frame)
            {
                if (!streaming)
                {
                    CheckDisplay();
                    if (plan.dxgi && !DesktopAdapter.Inspect(ScreenWidth, ScreenHeight).CanDuplicate)
                        throw new InvalidOperationException("主屏幕已变化。");
                    frame = Describe(frame, plan.codec, plan.dxgi);
                    streaming = true;
                }
                external.ThrowIfCancellationRequested();
                stopped.ThrowIfCancellationRequested();
                return submit(frame);
            }
            try
            {
                await EncodeAsync(tool, args, final ? 3500 : 2300, Forward, external, stopped).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (!streaming && !final && !external.IsCancellationRequested &&
                !stopped.IsCancellationRequested && ex is IOException or InvalidDataException)
            {
                // Never retry a disconnect, revocation, display change, or a
                // failed write. A retry is for encoder startup only.
                Debug.WriteLine($"Desktop startup failed: {plan.dxgi}, {plan.codec}, {plan.download}");
            }
        }
    }

    private async Task EncodeAsync(string tool, string args, int firstFrameTimeout, Func<ArraySegment<byte>, Task> submit,
        CancellationToken external, CancellationToken stopped)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(external, stopped);
        var token = deadline.Token;
        using var encoder = new Process
        {
            StartInfo = new ProcessStartInfo(tool, args)
            {
                WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory,
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            }
        };
        CheckDisplay();
        var interrupted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration registration;
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (!encoder.Start()) throw new IOException("无法启动桌面编码器。");
            registration = token.Register(() =>
            {
                interrupted.TrySetResult(true);
                Kill(encoder);
            });
        }
        try
        {
            encoder.BeginErrorReadLine();
            using var output = encoder.StandardOutput.BaseStream;
            var input = new byte[65536];
            var units = new AccessUnits();
            var displayClock = Stopwatch.StartNew();
            deadline.CancelAfter(firstFrameTimeout);
            while (true)
            {
                int n = await output.ReadAsync(input, 0, input.Length, token).ConfigureAwait(false);
                if (n == 0) throw new IOException("桌面编码已结束，请检查主屏幕和 FFmpeg。");
                foreach (var frame in units.Push(input, n))
                {
                    // EnumDisplaySettings can block in the driver. Display
                    // change notifications also stop the session immediately.
                    if (MonitorFromPoint(System.Drawing.Point.Empty, 1) != screen.monitor)
                        throw new InvalidOperationException("主屏幕已变化。");
                    if (displayClock.ElapsedMilliseconds >= 500)
                    {
                        CheckDisplay();
                        displayClock.Restart();
                    }
                    token.ThrowIfCancellationRequested();
                    // Hold at most one pending write. Stalled transport or encoder
                    // ends the session instead of queueing dependent P frames.
                    deadline.CancelAfter(3000);
                    var pending = submit(frame);
                    var change = resize?.FinishFrameAsync(pending, token);
                    if (change != null) pending = change;
                    if (!pending.IsCompleted && await Task.WhenAny(pending, interrupted.Task).ConfigureAwait(false) != pending)
                    {
                        _ = pending.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                        token.ThrowIfCancellationRequested();
                    }
                    if (change == null) await pending.ConfigureAwait(false);
                    else if (await change.ConfigureAwait(false)) return;
                    deadline.CancelAfter(3000);
                }
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            external.ThrowIfCancellationRequested();
            stopped.ThrowIfCancellationRequested();
            throw new IOException("桌面编码或传输超时，已停止共享。");
        }
        finally
        {
            registration.Dispose();
            Kill(encoder);
            if (!encoder.WaitForExit(2000)) throw new InvalidOperationException("旧的桌面编码器未能退出。");
        }
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            active?.Cancel();
        }
    }

    // Annex B start codes and NAL headers can cross arbitrary pipe reads.
    // The next AUD delimits the preceding frame, even with sliced x264 output.
    // An incomplete final frame is deliberately discarded on disconnect.
    internal sealed class AccessUnits
    {
        internal const int Limit = 8 * 1024 * 1024;
        // Keep the framing prefix outside the Annex B offsets and payload limit.
        private const int Header = DesktopWire.HeaderSize;
        private byte[] data = new byte[Header + 65536];
        private int length, zeros, prefix = -1, payload;
        private bool aud, sps, pps, idr, predicted, synced;
        private int lastType, audEnd;
        private byte[]? sequenceHeader, pictureHeader;

        // Some hardware drivers emit parameter sets only at stream startup.
        // Cache complete headers within one encoder run, never across restarts.
        private void FinishNal(int next)
        {
            if (lastType == 9) audEnd = next;
            if (lastType is not (7 or 8)) return;
            int size = next - payload + 1;
            if (size is < 2 or > 65535) throw new InvalidDataException("桌面参数集无效。");
            var nal = new byte[4 + size];
            nal[3] = 1;
            Buffer.BlockCopy(data, Header + payload - 1, nal, 4, size);
            if (lastType == 7) sequenceHeader = nal;
            else pictureHeader = nal;
        }

        private ArraySegment<byte> CompleteFrame(int size)
        {
            if (size > Limit || idr == predicted || (idr ? sps != pps || (!synced && !sps) : !synced || sps || pps))
                throw new InvalidDataException("桌面视频帧缺少必要数据。");
            if (idr && !sps)
            {
                if (sequenceHeader == null || pictureHeader == null || audEnd <= 0 ||
                    size > Limit - sequenceHeader.Length - pictureHeader.Length)
                    throw new InvalidDataException("桌面关键帧无效。");
                int extra = sequenceHeader.Length + pictureHeader.Length;
                var restored = new byte[Header + size + extra];
                Buffer.BlockCopy(data, Header, restored, Header, audEnd);
                sequenceHeader.CopyTo(restored, Header + audEnd);
                pictureHeader.CopyTo(restored, Header + audEnd + sequenceHeader.Length);
                Buffer.BlockCopy(data, Header + audEnd, restored, Header + audEnd + extra, size - audEnd);
                return new ArraySegment<byte>(restored, Header, size + extra);
            }
            return new ArraySegment<byte>(data, Header, size);
        }

        // The segment is borrowed until the next MoveNext. EncodeAsync awaits
        // the write before advancing, so the common path needs no frame copy.
        public IEnumerable<ArraySegment<byte>> Push(byte[] bytes, int count)
        {
            if ((uint)count > bytes.Length) throw new ArgumentOutOfRangeException(nameof(count));
            for (int i = 0; i < count; i++)
            {
                byte b = bytes[i];
                // A start code must begin with zero. Copy runs of other bytes
                // together, unless we are still decoding a split prefix/header.
                if (b != 0 && zeros == 0 && prefix < 0)
                {
                    int end = i + 1;
                    while (end < count && bytes[end] != 0) end++;
                    int run = end - i;
                    Reserve(run);
                    Buffer.BlockCopy(bytes, i, data, Header + length, run);
                    length += run;
                    i = end - 1;
                    continue;
                }
                Reserve(1);
                data[Header + length++] = b;
                if (prefix >= 0)
                {
                    int type = b & 31;
                    if ((b & 128) != 0 || (!aud && (prefix != 0 || type != 9)) || (aud && prefix <= payload))
                        throw new InvalidDataException("桌面视频数据无效。");
                    FinishNal(prefix);
                    lastType = type;
                    switch (type)
                    {
                        case 9:
                            if (aud)
                            {
                                yield return CompleteFrame(prefix);
                                audEnd = 0;
                                length -= prefix;
                                Buffer.BlockCopy(data, Header + prefix, data, Header, length);
                                synced = true;
                                sps = pps = idr = predicted = false;
                            }
                            aud = true;
                            break;
                        case 7: sps = true; break;
                        case 8: pps = true; break;
                        case 5: idr = true; break;
                        case 1: predicted = true; break;
                        case 6: case 10: case 11: case 12: break;
                        default: throw new InvalidDataException("不支持的桌面视频格式。");
                    }
                    payload = length;
                    prefix = -1;
                }
                else if (b == 1 && zeros >= 2) prefix = length - 1 - Math.Min(3, zeros);
                zeros = b == 0 ? zeros + 1 : 0;
            }
        }

        private void Reserve(int count)
        {
            if (count > Limit + 5 - length) throw new InvalidDataException("桌面帧超过大小限制。");
            int needed = Header + length + count;
            if (needed > data.Length)
                Array.Resize(ref data, Math.Max(needed, Math.Min(data.Length * 2, Header + Limit + 5)));
        }
    }
}
