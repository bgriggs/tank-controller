using BigMission.VictronSdk.Modbus;
using Microsoft.Extensions.Logging;

namespace TankController;

public interface ITemperature
{
    /// <summary>The longest a reading can take before it gives up.</summary>
    public TimeSpan ReadTimeout { get; }

    public Task<double?> GetTemperatureF(string ip, int port, byte sensorId, ILogger logger, CancellationToken cancellationToken);
}

internal class VictronTemp : ITemperature
{
    public TimeSpan ReadTimeout { get; }

    public VictronTemp() : this(TimeSpan.FromSeconds(10)) { }

    internal VictronTemp(TimeSpan readTimeout)
    {
        ReadTimeout = readTimeout;
    }

    public Task<double?> GetTemperatureF(string ip, int port, byte sensorId, ILogger logger, CancellationToken cancellationToken) =>
        CerboModbus.ReadAsync(ip, port, ReadTimeout, client => TemperatureSource.GetTemperatureF(client, sensorId, logger), cancellationToken);
}
