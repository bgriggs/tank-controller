namespace TankController.Tests;

[TestClass]
public sealed class DcSystemServiceTests
{
    private static ServiceHarness CreateHarness(double lowAmps = 18)
    {
        var harness = new ServiceHarness();
        harness.Configuration["DcSystemLowAmps"] = lowAmps.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return harness;
    }

    [TestMethod]
    public async Task DrawBelowLowAmps_FlashesTheSystemLed()
    {
        await using var harness = CreateHarness();
        harness.DcSystem.Amps = 3.2;
        await harness.StartAsync();

        await harness.ReadAsync(30);

        Assert.IsTrue(harness.Relay.IsOn);
        Assert.IsTrue(harness.SystemLed.IsOn);
        harness.Time.Advance(StatusLed.FlashHalfPeriod);
        Assert.IsFalse(harness.SystemLed.IsOn);
        harness.Time.Advance(StatusLed.FlashHalfPeriod);
        Assert.IsTrue(harness.SystemLed.IsOn);
    }

    [TestMethod]
    public async Task DrawAtOrAboveLowAmps_KeepsTheSystemLedSteady()
    {
        await using var harness = CreateHarness();
        harness.DcSystem.Amps = 3.2;
        await harness.StartAsync();
        await harness.ReadAsync(30);
        await harness.NextIntervalAsync();
        harness.DcSystem.Amps = 18;

        await harness.ReadAsync(30);

        Assert.IsTrue(harness.SystemLed.IsOn);
        harness.Time.Advance(StatusLed.FlashHalfPeriod * 3);
        Assert.IsTrue(harness.SystemLed.IsOn);
    }

    [TestMethod]
    public async Task FailedOrMissingDcReading_KeepsTheSystemLedSteady()
    {
        await using var harness = CreateHarness();
        harness.DcSystem.Fail = true;
        await harness.StartAsync();

        await harness.ReadAsync(30);

        Assert.AreEqual(1, harness.DcSystem.Requests);
        harness.Time.Advance(StatusLed.FlashHalfPeriod * 3);
        Assert.IsTrue(harness.SystemLed.IsOn);
        Assert.IsTrue(harness.Relay.IsOn);
    }

    [TestMethod]
    public async Task SensorError_TurnsTheSystemLedOff_EvenWhileTheDrawIsLow()
    {
        await using var harness = CreateHarness();
        harness.DcSystem.Amps = 3.2;
        await harness.StartAsync();
        await harness.ReadAsync(30);
        await harness.NextIntervalAsync();

        await harness.FailReadAsync(new IOException("Modbus timeout"));

        Assert.IsFalse(harness.SystemLed.IsOn);
        harness.Time.Advance(StatusLed.FlashHalfPeriod * 3);
        Assert.IsFalse(harness.SystemLed.IsOn);
    }

    [TestMethod]
    public async Task LowAmpsZero_TurnsTheCheckOff()
    {
        await using var harness = CreateHarness(lowAmps: 0);
        harness.DcSystem.Amps = 3.2;
        await harness.StartAsync();

        await harness.ReadAsync(30);

        Assert.AreEqual(0, harness.DcSystem.Requests);
        harness.Time.Advance(StatusLed.FlashHalfPeriod);
        Assert.IsTrue(harness.SystemLed.IsOn);
    }

    [TestMethod]
    public async Task Stop_TurnsTheFlashingLedOff()
    {
        await using var harness = CreateHarness();
        harness.DcSystem.Amps = 3.2;
        await harness.StartAsync();
        await harness.ReadAsync(30);
        await harness.NextIntervalAsync();

        await harness.StopAsync();

        Assert.IsFalse(harness.SystemLed.IsOn);
        harness.Time.Advance(StatusLed.FlashHalfPeriod * 3);
        Assert.IsFalse(harness.SystemLed.IsOn);
    }
}
