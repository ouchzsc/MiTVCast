using System.Diagnostics;
using System.IO;

namespace MiTVCast;

// Only an authenticated automatic session has one of these. The input loop
// posts one request. The sole video writer commits it between complete frames.
internal sealed class DesktopResize
{
    internal const int MinIntervalMs = 750;
    private readonly int screenWidth, screenHeight;
    private readonly Func<int, int, CancellationToken, Task> acknowledge;
    private readonly Func<long> milliseconds;
    private readonly object gate = new();
    private (int width, int height)? pending;
    private long nextAllowed;
    internal (int width, int height) Size { get; private set; }

    internal DesktopResize(int screenWidth, int screenHeight, (int width, int height) initial,
        Func<int, int, CancellationToken, Task> acknowledge, Func<long>? milliseconds = null)
    {
        this.screenWidth = screenWidth;
        this.screenHeight = screenHeight;
        this.acknowledge = acknowledge;
        var clock = Stopwatch.StartNew();
        this.milliseconds = milliseconds ?? (() => clock.ElapsedMilliseconds);
        Size = Fit(initial);
    }

    private (int width, int height) Fit((int width, int height) canvas) =>
        DesktopQuality.FitCanvas(screenWidth, screenHeight, canvas.width, canvas.height);

    internal void Request((int width, int height) canvas)
    {
        lock (gate)
        {
            if (pending != null) throw new InvalidDataException("上次画面调整尚未完成。");
            pending = Fit(canvas);
        }
    }

    // Do not delay input, heartbeats or the old stream to enforce the rate
    // limit. Only a size change requires a fresh encoder with a new IDR.
    internal async Task<bool> FinishFrameAsync(Task write, CancellationToken token)
    {
        await write.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        (int width, int height) requested;
        lock (gate)
        {
            if (pending == null || milliseconds() < nextAllowed) return false;
            requested = pending.Value;
            pending = null;
        }
        await acknowledge(requested.width, requested.height, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        bool changed = Size != requested;
        Size = requested;
        nextAllowed = milliseconds() + MinIntervalMs;
        return changed;
    }
}
