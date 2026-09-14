using Microsoft.Extensions.Time.Testing;

namespace TankController.Tests;

/// <summary>
/// Fake clock that signals whenever an armed timer is created. The service creates its watchdog
/// disarmed, so each signal marks the loop starting its delay between readings.
/// </summary>
internal sealed class SignalingTimeProvider : FakeTimeProvider
{
    private readonly SemaphoreSlim delayStarted = new(0);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        if (dueTime != Timeout.InfiniteTimeSpan)
            delayStarted.Release();
        return timer;
    }

    public Task WaitForDelayAsync() => delayStarted.WaitOrTimeoutAsync("the service loop to start its interval delay");
}
