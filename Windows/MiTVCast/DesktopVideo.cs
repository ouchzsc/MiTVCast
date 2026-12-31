using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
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
    private CancellationTokenSource? active;
    private bool started, disposed;

    public int ScreenWidth => screen.width;
    public int ScreenHeight => screen.height;
    public int Width { get; }
    public int Height { get; }

    public DesktopVideo(int maxWidth, int maxHeight, int fps)
    {
        screen = Primary();
        (Width, Height) = Fit(ScreenWidth, ScreenHeight, maxWidth, maxHeight, fps);
        this.fps = fps;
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
        if ((maxWidth, maxHeight, fps) is not ((1280, 720, 30) or (1920, 1080, 30) or (1920, 1080, 60)))
            throw new ArgumentOutOfRangeException(nameof(fps), "不支持该桌面画质。");
        if (width < 2 || height < 2 || (long)width * height > 33554432)
            throw new IOException("主屏幕尺寸超出支持范围。");
        double scale = Math.Min(1, Math.Min((double)maxWidth / width, (double)maxHeight / height));
        int Even(int n) => Math.Min(n & ~1, (int)Math.Round(n * scale / 2) * 2);
        var size = (width: Even(width), height: Even(height));
        if (size.width < 2 || size.height < 2) throw new IOException("主屏幕比例异常。");
        return size;
    }

    internal static string Arguments(int screenWidth, int screenHeight, int width, int height, int fps)
    {
        int rate = height <= 720 ? 6000 : fps == 60 ? 18000 : 11000;
        // Only the primary monitor, cursor included. FFmpeg must fail on a
        // broken output pipe if the parent disappears. No file or network sink.
        return string.Format(CultureInfo.InvariantCulture,
            "-hide_banner -nostdin -loglevel error -xerror -f gdigrab -framerate {4} -draw_mouse 1 " +
            "-offset_x 0 -offset_y 0 -video_size {0}x{1} -i desktop -map 0:v:0 -an -sn -dn " +
            "-filter_threads 2 -vf scale={2}:{3}:flags=fast_bilinear,setsar=1 -pix_fmt yuv420p " +
            "-fps_mode passthrough -c:v libx264 -preset ultrafast -tune zerolatency -bf 0 -g {4} " +
            "-sc_threshold 0 -crf 21 -maxrate {5}k -bufsize {6}k -x264-params aud=1:repeat-headers=1:annexb=1 " +
            "-flush_packets 1 -f h264 pipe:1", screenWidth, screenHeight, width, height, fps, rate, rate / 2);
    }

    public async Task RunAsync(Func<byte[], Task> submit, CancellationToken token)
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
        if (Primary() != screen) throw new IOException("主屏幕已变化，桌面共享已停止。请重新连接。");
    }

    private async Task CaptureAsync(Func<byte[], Task> submit, CancellationToken external, CancellationToken stopped)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(external, stopped);
        var token = deadline.Token;
        token.ThrowIfCancellationRequested();
        var tool = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe");
        if (!File.Exists(tool) || (File.GetAttributes(tool) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("桌面共享需要安装带 FFmpeg 的 MiTVCast 完整版。");
        using var executable = new FileStream(tool, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var encoder = new Process
        {
            StartInfo = new ProcessStartInfo(tool, Arguments(ScreenWidth, ScreenHeight, Width, Height, fps))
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
            deadline.CancelAfter(10000);
            while (true)
            {
                int n = await output.ReadAsync(input, 0, input.Length, token).ConfigureAwait(false);
                if (n == 0) throw new IOException("桌面编码已结束，请检查主屏幕和 FFmpeg。");
                foreach (var frame in units.Push(input, n))
                {
                    CheckDisplay();
                    token.ThrowIfCancellationRequested();
                    // Hold at most one pending write. Stalled transport or encoder
                    // ends the session instead of queueing dependent P frames.
                    deadline.CancelAfter(3000);
                    var pending = submit(frame);
                    if (!pending.IsCompleted && await Task.WhenAny(pending, interrupted.Task).ConfigureAwait(false) != pending)
                    {
                        _ = pending.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                        token.ThrowIfCancellationRequested();
                    }
                    await pending.ConfigureAwait(false);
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
            encoder.WaitForExit(2000);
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
        private byte[] data = new byte[65536];
        private int length, zeros, prefix = -1, payload;
        private bool aud, sps, pps, idr, predicted, synced;

        public IEnumerable<byte[]> Push(byte[] bytes, int count)
        {
            if ((uint)count > bytes.Length) throw new ArgumentOutOfRangeException(nameof(count));
            for (int i = 0; i < count; i++)
            {
                byte b = bytes[i];
                if (length == Limit + 5) throw new InvalidDataException("桌面帧超过大小限制。");
                if (length == data.Length) Array.Resize(ref data, Math.Min(data.Length * 2, Limit + 5));
                data[length++] = b;
                if (prefix >= 0)
                {
                    int type = b & 31;
                    if ((b & 128) != 0 || (!aud && (prefix != 0 || type != 9)) || (aud && prefix <= payload))
                        throw new InvalidDataException("桌面视频数据无效。");
                    switch (type)
                    {
                        case 9:
                            if (aud)
                            {
                                if (prefix > Limit || idr == predicted || (idr ? !sps || !pps : !synced || sps || pps))
                                    throw new InvalidDataException("桌面视频帧缺少必要数据。");
                                var frame = new byte[prefix];
                                Buffer.BlockCopy(data, 0, frame, 0, prefix);
                                length -= prefix;
                                Buffer.BlockCopy(data, prefix, data, 0, length);
                                synced = true;
                                sps = pps = idr = predicted = false;
                                yield return frame;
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
    }
}
