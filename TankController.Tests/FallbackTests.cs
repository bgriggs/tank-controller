namespace TankController.Tests;

/// <summary>
/// The tank temperature fallback, run through the real control loop: the Tanks sensor while it reads, the Outside
/// sensor while it doesn't, and heat when neither does. The harness's thresholds switch on at or below 34F and off
/// above 36F. Readings are a minute apart and each read can take 10 seconds, so a reading goes stale after 2 minutes
/// 40 seconds. The fallback answers at once with whatever the test sets, and gives nothing unless it sets something.
/// </summary>
[TestClass]
public sealed class FallbackTests
{
    // ── Which reading is acted on ────────────────────────────────────────────

    [TestMethod]
    public async Task TanksReading_IsActedOn_AndTheFallbackIsNotRead()
    {
        await using var harness = new ServiceHarness();
        harness.Temperature.OutsideF = 50;
        await harness.StartAsync();

        await harness.ReadAsync(30);

        Assert.IsTrue(harness.Relay.IsOn);
        var snapshot = harness.Tracker.GetSnapshot();
        Assert.AreEqual(ReadingSource.Tanks, snapshot.TemperatureSource);
        Assert.AreEqual(harness.Time.GetUtcNow().UtcDateTime, snapshot.TemperatureReadAt);
        Assert.AreEqual(30.0, snapshot.CurrentTemperatureF);
        Assert.AreEqual(0, harness.Temperature.FallbackRequests);
    }

    [TestMethod]
    public async Task ConfiguredNames_LabelTheReadingInForce_WhenTheMainSensorIsOutside()
    {
        await using var harness = new ServiceHarness();
        harness.Configuration["SensorName"] = "outside";
        harness.Configuration["FallbackSensorVRMInstance"] = "33";
        harness.Configuration["FallbackSensorName"] = "tanks";
        harness.Temperature.OutsideF = 50;
        await harness.StartAsync();
        await harness.ReadAsync(30);

        Assert.AreEqual("outside", harness.Tracker.GetSnapshot().TemperatureSource);
        Assert.IsTrue(harness.Relay.IsOn);

        // The main sensor stops reading until its reading goes stale; the fallback, warm, takes over and turns the heat off
        await harness.NextIntervalAsync();
        await harness.ReadAsync(null);
        await harness.NextIntervalAsync();
        await harness.ReadAsync(null);
        await harness.NextIntervalAsync();

        Assert.AreEqual(("10.1.2.3", 502, (byte)33), harness.Temperature.LastFallbackRequest);
        Assert.AreEqual("tanks", harness.Tracker.GetSnapshot().TemperatureSource);
        Assert.IsFalse(harness.Relay.IsOn);
    }

    [TestMethod]
    public async Task TanksNotReading_ActsOnTheOutsideSensor_ThenOnTheTanksSensorWhenItReturns()
    {
        await using var harness = new ServiceHarness();
        harness.Temperature.OutsideF = 30;
        await harness.StartAsync();
        await harness.ReadAsync(40);
        await harness.NextIntervalAsync();
        await harness.FailReadAsync(new TimeoutException("No temperature reading"));
        // Read as soon as the Tanks sensor misses, but not acted on while the Tanks reading is still current
        Assert.AreEqual(("10.1.2.3", 502, (byte)34), harness.Temperature.LastFallbackRequest);
        Assert.AreEqual(ReadingSource.Tanks, harness.Tracker.GetSnapshot().TemperatureSource);
        Assert.IsFalse(harness.Relay.IsOn);
        await harness.NextIntervalAsync();
        await harness.ReadAsync(null);
        var outsideReadAt = harness.Time.GetUtcNow().UtcDateTime;

        // The Tanks reading goes stale between rounds
        await harness.NextIntervalAsync();

        var snapshot = harness.Tracker.GetSnapshot();
        Assert.AreEqual(ReadingSource.Outside, snapshot.TemperatureSource);
        Assert.AreEqual(outsideReadAt, snapshot.TemperatureReadAt);
        Assert.AreEqual(30.0, snapshot.CurrentTemperatureF);
        Assert.IsTrue(harness.Relay.IsOn);
        Assert.AreEqual(30.0, snapshot.RecentEvents[0].TemperatureF);

        await harness.ReadAsync(40);

        snapshot = harness.Tracker.GetSnapshot();
        Assert.AreEqual(ReadingSource.Tanks, snapshot.TemperatureSource);
        Assert.AreEqual(40.0, snapshot.CurrentTemperatureF);
        Assert.IsFalse(harness.Relay.IsOn);
    }

    [TestMethod]
    public async Task FallbackSensor_IsTheConfiguredOne()
    {
        await using var harness = new ServiceHarness();
        harness.Configuration["FallbackSensorVRMInstance"] = "35";
        await harness.StartAsync();

        await harness.ReadAsync(null);

        Assert.AreEqual(("10.1.2.3", 502, (byte)35), harness.Temperature.LastFallbackRequest);
    }

    // ── Neither sensor reading ───────────────────────────────────────────────

    [TestMethod]
    public async Task NeitherSensorReading_TurnsTheHeatOn_UntilTheTanksSensorReturns()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(40);
        await harness.NextIntervalAsync();
        await harness.FailReadAsync(new TimeoutException("No temperature reading"));
        await harness.NextIntervalAsync();
        await harness.FailReadAsync(new TimeoutException("No temperature reading"));
        Assert.IsFalse(harness.Relay.IsOn);

        await harness.NextIntervalAsync();

        Assert.IsTrue(harness.Relay.IsOn);
        Assert.IsTrue(harness.HeatLed.IsOn);
        var snapshot = harness.Tracker.GetSnapshot();
        Assert.IsNull(snapshot.TemperatureSource);
        Assert.IsNull(snapshot.TemperatureReadAt);
        // Kept as the last value, as it always has been; the source says it isn't current
        Assert.AreEqual(40.0, snapshot.CurrentTemperatureF);
        Assert.IsNull(snapshot.RecentEvents[0].TemperatureF);

        await harness.ReadAsync(40);

        Assert.IsFalse(harness.Relay.IsOn);
        Assert.AreEqual(ReadingSource.Tanks, harness.Tracker.GetSnapshot().TemperatureSource);
    }

    [TestMethod]
    public async Task NeitherSensorReading_TurnsTheHeatOn_UntilTheOutsideSensorReturns()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(40);
        await harness.NextIntervalAsync();
        await harness.FailReadAsync(new TimeoutException("No temperature reading"));
        await harness.NextIntervalAsync();
        await harness.FailReadAsync(new TimeoutException("No temperature reading"));
        await harness.NextIntervalAsync();
        Assert.IsTrue(harness.Relay.IsOn);
        harness.Temperature.OutsideF = 40;

        await harness.FailReadAsync(new TimeoutException("No temperature reading"));

        Assert.AreEqual(ReadingSource.Outside, harness.Tracker.GetSnapshot().TemperatureSource);
        Assert.IsFalse(harness.Relay.IsOn);
    }

    [TestMethod]
    public async Task ReadsThatHang_StillTurnTheHeatOn_ThroughTheTimer()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(40);
        await harness.NextIntervalAsync();
        var requests = harness.Temperature.Requests;

        // The Tanks read is never answered, so no round of readings reaches the heater control
        harness.Time.Advance(TimeSpan.FromMinutes(2));

        Assert.AreEqual(requests, harness.Temperature.Requests);
        Assert.AreEqual(0, harness.Temperature.FallbackRequests);
        Assert.IsTrue(harness.Relay.IsOn);
        Assert.IsNull(harness.Tracker.GetSnapshot().TemperatureSource);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WhileNeitherSensorReads_TheTimerDoesNotSpin(bool withOnOverride)
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(40);
        if (withOnOverride)
            Assert.IsTrue(harness.Control.SetOverride(OverrideMode.On, 720).Success);
        await harness.NextIntervalAsync();
        var firings = harness.Time.Firings;

        // Half an hour with the Tanks read hung: the loop's own delay can't fire, the watchdog fires once, and the heater
        // control's timer once, when the reading goes stale. A second at a time, because one long jump moves the fake
        // clock to its end before firing anything, which would hide a timer that re-arms itself.
        for (var second = 0; second < 30 * 60; second++)
            harness.Time.Advance(TimeSpan.FromSeconds(1));

        Assert.IsTrue(harness.Relay.IsOn);
        Assert.IsLessThanOrEqualTo(3, harness.Time.Firings - firings);
    }

    // ── The bug this closes: a sensor dying above the off threshold ─────────

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SensorDyingAboveTheOffThreshold_DoesNotLeaveTheHeatOff(bool withOffOverride)
    {
        await using var harness = new ServiceHarness();
        // The thresholds in appsettings.json
        harness.Configuration["TempThresholdDegF"] = "34";
        harness.Configuration["TempThresholdOffDegF"] = "34.5";
        await harness.StartAsync();
        await harness.ReadAsync(35);
        Assert.IsFalse(harness.Relay.IsOn);
        if (withOffOverride)
            Assert.IsTrue(harness.Control.SetOverride(OverrideMode.Off, 720).Success);

        // Every read fails from here, the fallback's too
        harness.Temperature.FailOutside = true;
        for (var round = 0; round < 3; round++)
        {
            await harness.NextIntervalAsync();
            await harness.FailReadAsync(new TimeoutException("No temperature reading"));
        }

        Assert.IsNull(harness.Control.Current);
        Assert.IsTrue(harness.Relay.IsOn);
        Assert.IsNull(harness.Tracker.GetSnapshot().TemperatureSource);

        // And it stays on for as long as the sensors are dead
        for (var round = 0; round < 10; round++)
        {
            await harness.NextIntervalAsync();
            await harness.FailReadAsync(new TimeoutException("No temperature reading"));
            Assert.IsTrue(harness.Relay.IsOn);
        }
    }

    [TestMethod]
    public async Task SensorDyingAboveTheOffThreshold_WithTheOutsideSensorReading_FollowsTheOutsideReading()
    {
        await using var harness = new ServiceHarness();
        harness.Configuration["TempThresholdOffDegF"] = "34.5";
        await harness.StartAsync();
        await harness.ReadAsync(35);
        harness.Temperature.OutsideF = 28;

        for (var round = 0; round < 3; round++)
        {
            await harness.NextIntervalAsync();
            await harness.FailReadAsync(new TimeoutException("No temperature reading"));
        }

        Assert.AreEqual(ReadingSource.Outside, harness.Tracker.GetSnapshot().TemperatureSource);
        Assert.IsTrue(harness.Relay.IsOn);
    }

    // ── Overrides on the fallback ────────────────────────────────────────────

    [TestMethod]
    public async Task OffOverride_IsJudgedAgainstTheOutsideReading_AndEndsWhenItReachesTheFloor()
    {
        await using var harness = new ServiceHarness();
        harness.Temperature.OutsideF = 40;
        await harness.StartAsync();
        await harness.ReadAsync(35);
        var off = harness.Control.SetOverride(OverrideMode.Off, 720).Override;
        for (var round = 0; round < 3; round++)
        {
            await harness.NextIntervalAsync();
            await harness.FailReadAsync(new TimeoutException("No temperature reading"));
        }
        // On the fallback now, and it's above the floor, so the override holds
        Assert.AreEqual(ReadingSource.Outside, harness.Tracker.GetSnapshot().TemperatureSource);
        Assert.AreEqual(off, harness.Control.Current);
        Assert.IsFalse(harness.Relay.IsOn);

        harness.Temperature.OutsideF = 33;
        await harness.NextIntervalAsync();
        await harness.FailReadAsync(new TimeoutException("No temperature reading"));

        Assert.IsNull(harness.Control.Current);
        Assert.IsTrue(harness.Relay.IsOn);
        Assert.AreEqual(33.0, harness.Tracker.GetSnapshot().RecentEvents[0].TemperatureF);
    }

    [TestMethod]
    public async Task OffOverride_RefusedWhenTheOutsideReadingInForceIsAtTheFloor()
    {
        await using var harness = new ServiceHarness();
        harness.Temperature.OutsideF = 33;
        await harness.StartAsync();

        await harness.ReadAsync(null);

        var result = harness.Control.SetOverride(OverrideMode.Off, 60);
        Assert.IsFalse(result.Success);
        Assert.Contains("outside sensor", Assert.ContainsSingle(result.Errors));
    }

    [TestMethod]
    public async Task OffOverride_ExpiringOnTheFallback_HandsTheRelayToTheOutsideReading()
    {
        await using var harness = new ServiceHarness();
        harness.Temperature.OutsideF = 34;
        await harness.StartAsync();
        await harness.ReadAsync(35);
        harness.Control.SetOverride(OverrideMode.Off, 5);
        for (var minute = 1; minute < 5; minute++)
        {
            await harness.NextIntervalAsync();
            await harness.FailReadAsync(new TimeoutException("No temperature reading"));
        }
        Assert.AreEqual(ReadingSource.Outside, harness.Tracker.GetSnapshot().TemperatureSource);
        Assert.IsFalse(harness.Relay.IsOn);

        await harness.NextIntervalAsync();

        Assert.IsNull(harness.Control.Current);
        // 34F is at the on threshold: the Outside reading, not a stale Tanks one of 35F, decides
        Assert.IsTrue(harness.Relay.IsOn);
    }

    [TestMethod]
    public async Task OffOverride_EndingWhenNeitherSensorReads_TurnsTheHeatOn()
    {
        await using var harness = new ServiceHarness();
        harness.Temperature.OutsideF = 40;
        await harness.StartAsync();
        await harness.ReadAsync(35);
        harness.Control.SetOverride(OverrideMode.Off, 720);
        for (var round = 0; round < 3; round++)
        {
            await harness.NextIntervalAsync();
            await harness.FailReadAsync(new TimeoutException("No temperature reading"));
        }
        Assert.IsNotNull(harness.Control.Current);
        harness.Temperature.FailOutside = true;

        for (var round = 0; round < 3; round++)
        {
            await harness.NextIntervalAsync();
            await harness.FailReadAsync(new TimeoutException("No temperature reading"));
        }

        Assert.IsNull(harness.Control.Current);
        Assert.IsTrue(harness.Relay.IsOn);
        Assert.IsNull(harness.Tracker.GetSnapshot().TemperatureSource);
    }
}
