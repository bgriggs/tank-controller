using Microsoft.Extensions.Time.Testing;

namespace TankController.Tests;

/// <summary>
/// Fake clock that signals whenever an armed timer is created. The service creates its watchdog, and the
/// heater control its deadline timer, disarmed, so each signal marks the loop starting its delay between
/// readings. It also counts every timer callback, so a test can tell a timer that fires when due from one
/// that spins.
/// </summary>
internal sealed class SignalingTimeProvider : FakeTimeProvider
{
    private readonly SemaphoreSlim delayStarted = new(0);
    private int firings;

    /// <summary>How many times any timer's callback has run.</summary>
    public int Firings => Volatile.Read(ref firings);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(s =>
        {
            Interlocked.Increment(ref firings);
            callback(s);
        }, state, dueTime, period);
        if (dueTime != Timeout.InfiniteTimeSpan)
            delayStarted.Release();
        return timer;
    }

    public Task WaitForDelayAsync() => delayStarted.WaitOrTimeoutAsync("the service loop to start its interval delay");
}
