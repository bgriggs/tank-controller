using BigMission.VictronSdk.Modbus;
using Microsoft.Extensions.Logging;
using System.Net.Sockets;

namespace TankController;

public interface ITemperature
{
    public Task<double?> GetTemperatureF(string ip, int port, byte sensorId, ILogger logger, CancellationToken cancellationToken);
}

internal class VictronTemp : ITemperature
{
    private TimeSpan ReadTimeout { get; }

    public VictronTemp() : this(TimeSpan.FromSeconds(10)) { }

    internal VictronTemp(TimeSpan readTimeout)
    {
        ReadTimeout = readTimeout;
    }

    public async Task<double?> GetTemperatureF(string ip, int port, byte sensorId, ILogger logger, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ReadTimeout);

        // The SDK can't be canceled, so connect here and dispose the client to abort a connect or read that hangs.
        using var client = new TcpClient();
        using var abort = timeoutCts.Token.Register(client.Dispose);
        try
        {
            await client.ConnectAsync(ip, port, timeoutCts.Token);
            return await TemperatureSource.GetTemperatureF(client, sensorId, logger);
        }
        catch (Exception ex) when (timeoutCts.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"No temperature reading from {ip}:{port} within {ReadTimeout.TotalSeconds}s", ex);
        }
    }
}
