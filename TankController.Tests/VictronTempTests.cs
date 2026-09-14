using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;

namespace TankController.Tests;

/// <summary>
/// Runs against a loopback listener that accepts connections but never answers, which is how a
/// hung Cerbo looks to the Modbus client.
/// </summary>
[TestClass]
public sealed class VictronTempTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    private readonly TcpListener listener = new(IPAddress.Loopback, 0);

    private int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    [TestInitialize]
    public void Setup() => listener.Start();

    [TestCleanup]
    public void Cleanup() => listener.Dispose();

    [TestMethod]
    public async Task UnresponsiveCerbo_ThrowsTimeoutException()
    {
        var source = new VictronTemp(TimeSpan.FromMilliseconds(200));

        var read = source.GetTemperatureF("127.0.0.1", Port, 31, NullLogger.Instance, CancellationToken.None);

        await AssertCompletesAsync(read);
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => read);
    }

    [TestMethod]
    public async Task CanceledWhileWaitingForCerbo_ThrowsOperationCanceledException()
    {
        var source = new VictronTemp(TimeSpan.FromMinutes(5));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var read = source.GetTemperatureF("127.0.0.1", Port, 31, NullLogger.Instance, cts.Token);

        await AssertCompletesAsync(read);
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => read);
    }

    private static async Task AssertCompletesAsync(Task task)
    {
        var finished = await Task.WhenAny(task, Task.Delay(HangGuard));
        Assert.AreSame(task, finished, "The read did not give up on an unresponsive Cerbo.");
    }
}
