using System.IO;

namespace MiTVCast.Tests;

internal static class DesktopResizeTests
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        long now = 0;
        using var stream = new MemoryStream();
        using var wire = new DesktopWire();
        var resize = new DesktopResize(3840, 2160, (1920, 1200),
            (w, h, token) => wire.ResizeAsync(stream, w, h, token), () => now);
        check(resize.Size == (1920, 1080), "initial canvas fits the primary exactly once");
        await DesktopWire.SizeAsync(stream, resize.Size.width, resize.Size.height, default);

        // Stall the last old frame and ensure that it cannot be overtaken.
        var oldFrame = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = resize.FinishFrameAsync(oldFrame.Task, default);
        resize.Request((2560, 1600));
        check(!finished.IsCompleted && stream.Length == 4 && resize.Size == (1920, 1080),
            "a resize received during a pending write cannot interrupt the old frame");
        try { resize.Request((3840, 2160)); throw new Exception("Queued multiple canvas requests"); }
        catch (InvalidDataException) { check(true, "only one pending resize is accepted"); }
        await wire.FrameAsync(stream, new ArraySegment<byte>(new byte[] { 0, 0, 0, 0, 0, 0, 1, 65, 5 }, 4, 5), default);
        oldFrame.SetResult(true);
        check(await finished && resize.Size == (2560, 1440) && stream.ToArray().SequenceEqual(new byte[] {
            7, 128, 4, 56, 0, 0, 0, 5, 0, 0, 1, 65, 5, 255, 255, 255, 255, 10, 0, 5, 160 }),
            "the last old frame precedes the actual-size acknowledgement and encoder restart");

        long previous = stream.Length;
        resize.Request((2560, 1440));
        now = DesktopResize.MinIntervalMs - 1;
        check(!await resize.FinishFrameAsync(Task.CompletedTask, default) && stream.Length == previous,
            "throttling defers an early request without stopping the stream");
        now++;
        check(!await resize.FinishFrameAsync(Task.CompletedTask, default) && stream.Length == previous + 8 &&
            stream.ToArray().Skip((int)previous).SequenceEqual(new byte[] { 255, 255, 255, 255, 10, 0, 5, 160 }),
            "same fitted dimensions are acknowledged once without restarting");
        now += DesktopResize.MinIntervalMs;
        check(!await resize.FinishFrameAsync(Task.CompletedTask, default) && stream.Length == previous + 8,
            "no replay of an acknowledged resize");
        resize.Request((8192, 8192));
        check(await resize.FinishFrameAsync(Task.CompletedTask, default) && resize.Size == (3840, 2160),
            "another change uses the original primary dimensions rather than the previous output");

        previous = stream.Length;
        now += DesktopResize.MinIntervalMs;
        resize.Request((1280, 720));
        try
        {
            await resize.FinishFrameAsync(Task.FromException(new IOException()), default);
            throw new Exception("Swallowed failed frame");
        }
        catch (IOException) { check(stream.Length == previous, "a failed frame never triggers a resize acknowledgement"); }
        try
        {
            await resize.FinishFrameAsync(Task.CompletedTask, new CancellationToken(true));
            throw new Exception("Resized after stop");
        }
        catch (OperationCanceledException)
        {
            check(stream.Length == previous && resize.Size == (3840, 2160), "stop prevents acknowledgement and restart");
        }

        var blocked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        var other = new DesktopResize(3840, 2160, (1920, 1080), (_, _, _) => blocked.Task);
        other.Request((1280, 720));
        var waiting = other.FinishFrameAsync(Task.CompletedTask, stop.Token);
        check(!waiting.IsCompleted && other.Size == (1920, 1080), "no new encoder before the acknowledgement completes");
        stop.Cancel();
        blocked.SetResult(true);
        try { await waiting; throw new Exception("Started a new encoder after cancellation"); }
        catch (OperationCanceledException)
        {
            check(other.Size == (1920, 1080), "cancellation during the acknowledgement prevents restart");
        }
    }
}
