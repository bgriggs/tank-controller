using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace TankController.Tests;

/// <summary>
/// Temperature source driven by the test: each read waits until the test supplies a reading or the
/// service cancels it, which gives the test a known point at which the service loop is idle.
/// </summary>
internal sealed class ScriptedTemperature : ITemperature
{
    private readonly Channel<Func<double?>> readings = Channel.CreateUnbounded<Func<double?>>();
    private readonly SemaphoreSlim readRequested = new(0);

    public (string Ip, int Port, byte SensorId) LastRequest { get; private set; }

    public async Task<double?> GetTemperatureF(string ip, int port, byte sensorId, ILogger logger, CancellationToken cancellationToken)
    {
        LastRequest = (ip, port, sensorId);
        readRequested.Release();
        var reading = await readings.Reader.ReadAsync(cancellationToken);
        return reading();
    }

    public void Supply(double? temperatureF) => readings.Writer.TryWrite(() => temperatureF);

    public void Fail(Exception exception) => readings.Writer.TryWrite(() => throw exception);

    public Task WaitForReadAsync() => readRequested.WaitOrTimeoutAsync("the service to request a temperature reading");
}
