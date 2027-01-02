namespace MiTVCast;

// Only decoded positions enter this clock. Scrubbing, opening a new stream
// and cancelled seeks cannot displace a confirmed resume point.
internal sealed class OnlineProgress
{
    private readonly Action<int, int> save;
    private (int elapsed, int duration)? confirmed;
    internal int RetryPosition { get; private set; }

    internal OnlineProgress(int resume, Action<int, int> save)
    {
        RetryPosition = Math.Max(0, resume);
        this.save = save;
    }

    internal void Report(int elapsed, int duration, bool paused)
    {
        if (elapsed <= 0 || elapsed >= duration) return;
        confirmed = (elapsed, duration);
        if (paused || Math.Abs(elapsed - RetryPosition) >= 5) Checkpoint();
    }

    internal void Checkpoint()
    {
        if (confirmed is not { } time || time.elapsed == RetryPosition) return;
        RetryPosition = time.elapsed;
        save(time.elapsed, time.duration);
    }

    internal void Complete(int duration)
    {
        confirmed = null;
        RetryPosition = 0;
        if (duration > 0) save(duration, duration);
    }
}
