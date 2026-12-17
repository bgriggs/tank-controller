using System.Net;
using System.Net.Sockets;

namespace TankController.Tests;

[TestClass]
public sealed class DcSystemTests
{
    [TestMethod]
    public void ToAmps_DividesPowerByBatteryVoltage()
    {
        Assert.AreEqual(20.0, VictronDcSystem.ToAmps(265, 13.25));
        Assert.AreEqual(-5.0, VictronDcSystem.ToAmps(-65, 13.0));
    }

    [TestMethod]
    public void ToAmps_IsNull_WithoutABatteryVoltage()
    {
        Assert.IsNull(VictronDcSystem.ToAmps(265, 0));
    }

    [TestMethod]
    public async Task UnresponsiveCerbo_ThrowsTimeoutException()
    {
        // Accepts connections but never answers, which is how a hung Cerbo looks to the Modbus client
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var dcSystem = new VictronDcSystem(TimeSpan.FromMilliseconds(200));

        var read = dcSystem.GetDcSystemAmps("127.0.0.1", port, CancellationToken.None);

        Assert.AreSame(read, await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(10))), "The read did not give up on an unresponsive Cerbo.");
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => read);
    }
}
