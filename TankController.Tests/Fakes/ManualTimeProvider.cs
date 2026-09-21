using Microsoft.Extensions.Time.Testing;

namespace TankController.Tests;

/// <summary>
/// Fake clock whose timers never fire by themselves, only when the test fires them. That reaches timing a clock that
/// fires on time can't: a timer firing early, late, or not at all.
/// </summary>
internal sealed class ManualTimeProvider : FakeTimeProvider
{
    public List<ManualTimer> Timers { get; } = [];

    /// <summary>
    /// How far the clock moves each time a timestamp is read, so work that reads it more than once takes time, as real
    /// work does, and a deadline can pass partway through. Zero, the default, leaves the clock still.
    /// </summary>
    public TimeSpan StepPerTimestamp { get; set; }

    public override long GetTimestamp()
    {
        var timestamp = base.GetTimestamp();
        if (StepPerTimestamp > TimeSpan.Zero)
            Advance(StepPerTimestamp);
        return timestamp;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(callback, state, dueTime);
        Timers.Add(timer);
        return timer;
    }
}

internal sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
{
    /// <summary>What the timer was last armed with, or null while it's disarmed.</summary>
    public TimeSpan? DueTime { get; private set; } = Armed(dueTime);

    public bool Change(TimeSpan dueTime, TimeSpan period)
    {
        DueTime = Armed(dueTime);
        return true;
    }

    /// <summary>Runs the callback now, whatever the timer is armed for, as a timer that fires early or late would.</summary>
    public void Fire() => callback(state);

    public void Dispose() => DueTime = null;

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private static TimeSpan? Armed(TimeSpan dueTime) => dueTime == Timeout.InfiniteTimeSpan ? null : dueTime;
}
