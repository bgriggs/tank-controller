namespace TankController.Tests;

[TestClass]
public sealed class ServiceTests
{
    [TestMethod]
    public async Task Start_InitializesHardwareFromConfiguration_WithHeatOff()
    {
        await using var harness = new ServiceHarness();

        await harness.StartAsync();

        Assert.AreEqual(26, harness.Relay.GpioPin);
        Assert.AreEqual(23, harness.HeatLed.GpioPin);
        Assert.AreEqual(24, harness.SystemLed.GpioPin);
        Assert.IsFalse(harness.Relay.IsOn);
        Assert.AreEqual(1, harness.Relay.TurnOffCount);
        Assert.AreEqual(1, harness.HeatLed.TurnOffCount);
        Assert.AreEqual(("10.1.2.3", 502, (byte)31), harness.Temperature.LastRequest);
    }

    [TestMethod]
    [DataRow(34.0)]
    [DataRow(-5.0)]
    public async Task ReadingAtOrBelowOnThreshold_TurnsHeatOn(double temperatureF)
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();

        await harness.ReadAsync(temperatureF);

        Assert.IsTrue(harness.Relay.IsOn);
        Assert.IsTrue(harness.HeatLed.IsOn);
        Assert.IsTrue(harness.SystemLed.IsOn);
        var snapshot = harness.Tracker.GetSnapshot();
        Assert.IsTrue(snapshot.RelayIsOn);
        Assert.AreEqual(temperatureF, snapshot.CurrentTemperatureF);
        var relayEvent = Assert.ContainsSingle(snapshot.RecentEvents);
        Assert.IsTrue(relayEvent.IsOn);
        Assert.AreEqual(temperatureF, relayEvent.TemperatureF);
    }

    [TestMethod]
    public async Task ReadingAboveOffThreshold_TurnsHeatOff()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(30);
        await harness.NextIntervalAsync();

        await harness.ReadAsync(36.1);

        Assert.IsFalse(harness.Relay.IsOn);
        Assert.IsFalse(harness.HeatLed.IsOn);
        var snapshot = harness.Tracker.GetSnapshot();
        Assert.IsFalse(snapshot.RelayIsOn);
        Assert.HasCount(2, snapshot.RecentEvents);
    }

    [TestMethod]
    [DataRow(34.1)]
    [DataRow(36.0)]
    public async Task ReadingInHysteresisBand_KeepsHeatOn(double temperatureF)
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(30);
        await harness.NextIntervalAsync();

        await harness.ReadAsync(temperatureF);

        Assert.IsTrue(harness.Relay.IsOn);
        Assert.IsTrue(harness.HeatLed.IsOn);
        Assert.HasCount(1, harness.Tracker.GetSnapshot().RecentEvents);
    }

    [TestMethod]
    public async Task ReadingInHysteresisBand_LeavesHeatOff()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();

        await harness.ReadAsync(35);

        Assert.IsFalse(harness.Relay.IsOn);
        Assert.AreEqual(0, harness.Relay.TurnOnCount);
        var snapshot = harness.Tracker.GetSnapshot();
        Assert.AreEqual(35.0, snapshot.CurrentTemperatureF);
        Assert.IsEmpty(snapshot.RecentEvents);
    }

    [TestMethod]
    public async Task MissingReading_LeavesRelayAndLastTemperatureUnchanged()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(30);
        await harness.NextIntervalAsync();

        await harness.ReadAsync(null);

        Assert.IsTrue(harness.Relay.IsOn);
        Assert.AreEqual(30.0, harness.Tracker.GetSnapshot().CurrentTemperatureF);
    }

    [TestMethod]
    public async Task SensorError_TurnsSystemLedOff_UntilNextGoodReading()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(30);
        await harness.NextIntervalAsync();

        await harness.FailReadAsync(new IOException("Modbus timeout"));

        Assert.IsFalse(harness.SystemLed.IsOn);
        Assert.IsTrue(harness.Relay.IsOn);

        await harness.NextIntervalAsync();
        await harness.ReadAsync(30);

        Assert.IsTrue(harness.SystemLed.IsOn);
    }

    [TestMethod]
    public async Task Watchdog_TurnsSystemLedOff_WhenNoReadingCompletesWithinTwoIntervals()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(30);
        await harness.NextIntervalAsync();

        Assert.IsTrue(harness.SystemLed.IsOn);

        // The reading is left pending, so the loop never re-arms the watchdog. The loop is idle,
        // so the watchdog callback runs on this thread inside Advance.
        harness.Time.Advance(ServiceHarness.Interval);

        Assert.IsFalse(harness.SystemLed.IsOn);
    }

    [TestMethod]
    public async Task Stop_TurnsRelayAndLedsOff()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(30);
        await harness.NextIntervalAsync();

        await harness.StopAsync();

        Assert.IsFalse(harness.Relay.IsOn);
        Assert.IsFalse(harness.HeatLed.IsOn);
        Assert.IsFalse(harness.SystemLed.IsOn);
    }

    [TestMethod]
    public async Task ConfigurationReload_RestartsLoopWithNewSettings()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();

        harness.Configuration["RelayGPIOPin"] = "5";
        harness.Configuration["TempThresholdDegF"] = "40";
        harness.Configuration["TempThresholdOffDegF"] = "42";
        harness.Configuration.Reload();
        // The reload cancels the in-flight reading, and the loop restarts and requests a new one.
        await harness.Temperature.WaitForReadAsync();

        CollectionAssert.AreEqual(new[] { 26, 5 }, harness.Relay.InitializedPins);

        await harness.ReadAsync(38);

        Assert.IsTrue(harness.Relay.IsOn);
    }

    [TestMethod]
    public async Task OffThresholdBelowOnThreshold_DoesNotToggleRelay()
    {
        await using var harness = new ServiceHarness();
        harness.Configuration["TempThresholdOffDegF"] = "33";
        await harness.StartAsync();

        await harness.ReadAsync(33.5);

        Assert.IsTrue(harness.Relay.IsOn);
        Assert.AreEqual(1, harness.Relay.TurnOffCount); // only the startup turn-off
    }

    [TestMethod]
    public async Task CanceledReadNotCausedByShutdown_IsHandledAsSensorError()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(30);
        await harness.NextIntervalAsync();

        await harness.FailReadAsync(new OperationCanceledException());

        Assert.IsFalse(harness.SystemLed.IsOn);
        Assert.IsTrue(harness.Relay.IsOn);

        await harness.NextIntervalAsync();
        await harness.ReadAsync(30);

        // A loop restart would have re-initialized the pins and turned the relay off.
        Assert.IsTrue(harness.SystemLed.IsOn);
        CollectionAssert.AreEqual(new[] { 26 }, harness.Relay.InitializedPins);
        Assert.AreEqual(1, harness.Relay.TurnOffCount);
    }

    [TestMethod]
    public async Task Start_RecordsRelayOff_WhenTrackerStillShowsItOnFromBeforeRestart()
    {
        await using var harness = new ServiceHarness();
        harness.Tracker.RecordRelayOn(30);

        await harness.StartAsync();

        var snapshot = harness.Tracker.GetSnapshot();
        Assert.IsFalse(snapshot.RelayIsOn);
        Assert.AreEqual(new RelayEvent(harness.Time.GetUtcNow().UtcDateTime, IsOn: false, TemperatureF: null), snapshot.RecentEvents[0]);
    }

    [TestMethod]
    public async Task Stop_RecordsRelayOff_WithLastReading()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(30);
        await harness.NextIntervalAsync();
        await harness.ReadAsync(34.2);
        await harness.NextIntervalAsync();

        await harness.StopAsync();

        var snapshot = harness.Tracker.GetSnapshot();
        Assert.IsFalse(snapshot.RelayIsOn);
        Assert.IsFalse(snapshot.RecentEvents[0].IsOn);
        Assert.AreEqual(34.2, snapshot.RecentEvents[0].TemperatureF);
    }

    [TestMethod]
    public async Task ConfigurationReload_WithReadingInHysteresisBand_ShowsRelayOff()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(30);
        await harness.NextIntervalAsync();

        harness.Configuration.Reload();
        await harness.Temperature.WaitForReadAsync();
        await harness.ReadAsync(34.2);

        Assert.IsFalse(harness.Relay.IsOn);
        var snapshot = harness.Tracker.GetSnapshot();
        Assert.IsFalse(snapshot.RelayIsOn);
        // A single off event, recorded with the last reading when the loop stopped for the reload.
        Assert.HasCount(2, snapshot.RecentEvents);
        Assert.IsFalse(snapshot.RecentEvents[0].IsOn);
        Assert.AreEqual(30.0, snapshot.RecentEvents[0].TemperatureF);
    }

    [TestMethod]
    public async Task Stop_AfterMissingReading_RecordsRelayOffWithLastValidReading()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(30);
        await harness.NextIntervalAsync();
        await harness.ReadAsync(null);
        await harness.NextIntervalAsync();

        await harness.StopAsync();

        Assert.AreEqual(30.0, harness.Tracker.GetSnapshot().RecentEvents[0].TemperatureF);
    }
}
