namespace TankController.Tests;

internal static class SignalExtensions
{
    public static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    public static async Task WaitOrTimeoutAsync(this SemaphoreSlim signal, string description)
    {
        if (!await signal.WaitAsync(SignalTimeout))
            throw new TimeoutException($"Timed out waiting for {description}.");
    }
}
