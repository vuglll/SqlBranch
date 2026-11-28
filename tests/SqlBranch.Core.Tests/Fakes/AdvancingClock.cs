namespace SqlBranch.Core.Tests.Fakes;

/// <summary>Completes TimeProvider delays immediately while advancing a monotonic clock.</summary>
internal sealed class AdvancingClock : TimeProvider
{
    public TimeSpan Elapsed { get; private set; }

    public List<TimeSpan> Delays { get; } = [];

    public Action? OnDelay { get; set; }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Elapsed.Ticks;

    public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero) + Elapsed;

    public void Advance(TimeSpan duration) => Elapsed += duration;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Assert.Equal(Timeout.InfiniteTimeSpan, period);
        Delays.Add(dueTime);
        Advance(dueTime);
        OnDelay?.Invoke();
        callback(state);
        return new CompletedTimer();
    }

    private sealed class CompletedTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => false;

        public void Dispose() { }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
