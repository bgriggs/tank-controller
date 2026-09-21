using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace TankController.Tests;

/// <summary>
/// Temperature source driven by the test. Each read of the Tanks sensor waits until the test supplies a reading or the
/// service cancels it, which gives the test a known point at which the service loop is idle. Any other sensor is the
/// fallback, which answers at once with <see cref="OutsideF"/>: no reading unless the test sets one.
/// </summary>
internal sealed class ScriptedTemperature(byte tanksSensorId) : ITemperature
{
    private readonly Channel<Func<double?>> readings = Channel.CreateUnbounded<Func<double?>>();
    private readonly SemaphoreSlim readRequested = new(0);

    private int requests;
    private int fallbackRequests;

    /// <summary>The last Tanks sensor read.</summary>
    public (string Ip, int Port, byte SensorId) LastRequest { get; private set; }

    /// <summary>The last fallback sensor read.</summary>
    public (string Ip, int Port, byte SensorId) LastFallbackRequest { get; private set; }

    /// <summary>The real sensor's timeout. Reads here take no time unless the test advances the clock during one.</summary>
    public TimeSpan ReadTimeout { get; } = TimeSpan.FromSeconds(10);

    /// <summary>How many Tanks readings the service has asked for. A control loop restart abandons one and asks again.</summary>
    public int Requests => Volatile.Read(ref requests);

    /// <summary>How many fallback readings the service has asked for.</summary>
    public int FallbackRequests => Volatile.Read(ref fallbackRequests);

    /// <summary>What the fallback sensor reads, or null for no reading.</summary>
    public double? OutsideF { get; set; }

    /// <summary>Makes a fallback read fail, as a timed-out one does.</summary>
    public bool FailOutside { get; set; }

    public async Task<double?> GetTemperatureF(string ip, int port, byte sensorId, ILogger logger, CancellationToken cancellationToken)
    {
        if (sensorId != tanksSensorId)
        {
            LastFallbackRequest = (ip, port, sensorId);
            Interlocked.Increment(ref fallbackRequests);
            if (FailOutside)
                throw new TimeoutException("No fallback reading");
            return OutsideF;
        }

        LastRequest = (ip, port, sensorId);
        Interlocked.Increment(ref requests);
        readRequested.Release();
        var reading = await readings.Reader.ReadAsync(cancellationToken);
        return reading();
    }

    public void Supply(double? temperatureF) => readings.Writer.TryWrite(() => temperatureF);

    public void Fail(Exception exception) => readings.Writer.TryWrite(() => throw exception);

    public Task WaitForReadAsync() => readRequested.WaitOrTimeoutAsync("the service to request a temperature reading");
}
