namespace TankController.Tests;

/// <summary>
/// The tank heater override, run through the real control loop. The harness's thresholds switch on at or below 34F and
/// off above 36F; the freeze floor is 33F. Readings are a minute apart and can take up to 10 seconds, so a reading goes
/// stale after 2 minutes 20 seconds.
/// </summary>
[TestClass]
public sealed class OverrideTests
{
    // ── On ───────────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task On_TurnsHeatOnAtOnce_AndHoldsItWhateverTheThresholdsSay()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(40);
        var now = harness.Time.GetUtcNow().UtcDateTime;

        var result = harness.Control.SetOverride(OverrideMode.On, 240);

        Assert.IsTrue(result.Success);
        Assert.IsEmpty(result.Errors);
        var expected = new HeaterOverride(OverrideMode.On, now, now.AddMinutes(240));
        Assert.AreEqual(expected, result.Override);
        Assert.AreEqual(expected, harness.Control.Current);
        // Switched straight away, not at the next reading
        Assert.IsTrue(harness.Relay.IsOn);
        Assert.IsTrue(harness.HeatLed.IsOn);
        var snapshot = harness.Tracker.GetSnapshot();
        Assert.AreEqual(expected, snapshot.Override);
        Assert.IsTrue(snapshot.RelayIsOn);
        Assert.AreEqual(new RelayEvent(now, IsOn: true, TemperatureF: 40), Assert.ContainsSingle(snapshot.RecentEvents));

        await harness.NextIntervalAsync();
        await harness.ReadAsync(50);

        Assert.IsTrue(harness.Relay.IsOn);
        Assert.HasCount(1, harness.Tracker.GetSnapshot().RecentEvents);
    }

    [TestMethod]
    public async Task On_BeforeTheFirstReading_TurnsHeatOn_WithTheTemperatureUnknown()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();

        var result = harness.Control.SetOverride(OverrideMode.On, 60);

        Assert.IsTrue(result.Success);
        Assert.IsTrue(harness.Relay.IsOn);
        Assert.IsNull(Assert.ContainsSingle(harness.Tracker.GetSnapshot().RecentEvents).TemperatureF);
    }

    // ── Off and the freeze floor ─────────────────────────────────────────────

    [TestMethod]
    public async Task Off_TurnsHeatOffAtOnce_AndHoldsItWhateverTheThresholdsSay()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(33.5);
        Assert.IsTrue(harness.Relay.IsOn);

        var result = harness.Control.SetOverride(OverrideMode.Off, 60);

        Assert.IsTrue(result.Success);
        Assert.AreEqual(OverrideMode.Off, result.Override?.Mode);
        Assert.IsFalse(harness.Relay.IsOn);
        Assert.IsFalse(harness.HeatLed.IsOn);
        var snapshot = harness.Tracker.GetSnapshot();
        Assert.IsFalse(snapshot.RelayIsOn);
        Assert.AreEqual(new RelayEvent(harness.Time.GetUtcNow().UtcDateTime, IsOn: false, TemperatureF: 33.5), snapshot.RecentEvents[0]);

        await harness.NextIntervalAsync();
        await harness.ReadAsync(33.1);

        Assert.IsFalse(harness.Relay.IsOn);
        Assert.IsNotNull(harness.Tracker.GetSnapshot().Override);
    }

    [TestMethod]
    [DataRow(33.0)]
    [DataRow(20.0)]
    public async Task Off_EndsWhenTheTankReachesTheFreezeFloor_AndTheThresholdsTakeOver(double temperatureF)
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(40);
        Assert.IsTrue(harness.Control.SetOverride(OverrideMode.Off, 240).Success);
        await harness.NextIntervalAsync();

        await harness.ReadAsync(temperatureF);

        Assert.IsNull(harness.Control.Current);
        var snapshot = harness.Tracker.GetSnapshot();
        Assert.IsNull(snapshot.Override);
        Assert.IsTrue(harness.Relay.IsOn);
        Assert.IsTrue(harness.HeatLed.IsOn);
        Assert.AreEqual(new RelayEvent(harness.Time.GetUtcNow().UtcDateTime, IsOn: true, temperatureF), snapshot.RecentEvents[0]);
    }

    [TestMethod]
    public async Task Off_EndingAtTheFreezeFloor_LeavesTheRelayToTheThresholds_EvenWhenTheyAreSetBelowIt()
    {
        await using var harness = new ServiceHarness();
        harness.Configuration["TempThresholdDegF"] = "30";
        harness.Configuration["TempThresholdOffDegF"] = "32";
        await harness.StartAsync();
        await harness.ReadAsync(40);
        Assert.IsTrue(harness.Control.SetOverride(OverrideMode.Off, 240).Success);
        await harness.NextIntervalAsync();

        await harness.ReadAsync(33);

        // The override has ended, and the thresholds, not the floor, decide the relay
        Assert.IsNull(harness.Tracker.GetSnapshot().Override);
        Assert.IsFalse(harness.Relay.IsOn);
    }

    [TestMethod]
    [DataRow(33.0)]
    [DataRow(32.9)]
    [DataRow(-10.0)]
    public async Task Off_AtOrBelowTheFreezeFloor_IsRefused(double temperatureF)
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(temperatureF);

        var result = harness.Control.SetOverride(OverrideMode.Off, 60);

        Assert.IsFalse(result.Success);
        Assert.Contains("freeze floor", Assert.ContainsSingle(result.Errors));
        Assert.IsNull(result.Override);
        Assert.IsNull(harness.Tracker.GetSnapshot().Override);
        Assert.IsTrue(harness.Relay.IsOn);
        Assert.AreEqual(1, harness.Relay.TurnOffCount); // only the startup turn-off
    }

    [TestMethod]
    public async Task Off_BeforeTheFirstReading_IsRefused()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();

        var result = harness.Control.SetOverride(OverrideMode.Off, 60);

        Assert.IsFalse(result.Success);
        Assert.Contains("isn't known", Assert.ContainsSingle(result.Errors));
        Assert.IsNull(harness.Control.Current);
    }

    [TestMethod]
    public async Task Off_AfterOneMissedReading_IsStillAllowed()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(40);
        await harness.NextIntervalAsync();
        await harness.ReadAsync(null);
        await harness.NextIntervalAsync();

        Assert.IsTrue(harness.Control.SetOverride(OverrideMode.Off, 60).Success);
    }

    [TestMethod]
    public async Task Off_AfterTwoMissedReadings_IsRefused()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(40);
        await harness.NextIntervalAsync();
        await harness.ReadAsync(null);
        await harness.NextIntervalAsync();
        await harness.FailReadAsync(new IOException("Modbus timeout"));
        await harness.NextIntervalAsync();

        var result = harness.Control.SetOverride(OverrideMode.Off, 60);

        // The last reading was above the floor, but it's too old to show the tank isn't freezing now
        Assert.IsFalse(result.Success);
        Assert.Contains("isn't known", Assert.ContainsSingle(result.Errors));
    }

    [TestMethod]
    [DataRow(33.5)]
    [DataRow(40.0)]
    public async Task Off_EndsWhenReadsKeepFailing_AndTheHeatComesOn_WhateverTheLastReading(double lastReadingF)
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(lastReadingF);
        Assert.IsTrue(harness.Control.SetOverride(OverrideMode.Off, 240).Success);
        await harness.NextIntervalAsync();
        await harness.FailReadAsync(new TimeoutException("No temperature reading"));
        await harness.NextIntervalAsync();
        await harness.FailReadAsync(new TimeoutException("No temperature reading"));
        Assert.IsNotNull(harness.Control.Current);
        Assert.IsFalse(harness.Relay.IsOn);

        // The reading goes stale between rounds, so the heater control's timer notices, not a round of readings
        await harness.NextIntervalAsync();

        Assert.IsNull(harness.Control.Current);
        Assert.IsNull(harness.Tracker.GetSnapshot().Override);
        // Neither sensor is reading (the fallback gives nothing here), so the heat comes on rather than following a stale
        // value
        Assert.IsTrue(harness.Relay.IsOn);
        Assert.IsNull(harness.Tracker.GetSnapshot().TemperatureSource);
    }

    [TestMethod]
    public async Task Off_EndsWhenTheSensorKeepsGivingNoReading()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(33.5);
        harness.Control.SetOverride(OverrideMode.Off, 240);
        await harness.NextIntervalAsync();
        await harness.ReadAsync(null);
        await harness.NextIntervalAsync();
        await harness.ReadAsync(null);
        Assert.IsNotNull(harness.Control.Current);

        await harness.NextIntervalAsync();

        Assert.IsNull(harness.Control.Current);
        Assert.IsTrue(harness.Relay.IsOn);
    }

    [TestMethod]
    public async Task Off_IsHeldThroughOneReadThatTimesOut()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(33.5);
        var off = harness.Control.SetOverride(OverrideMode.Off, 240).Override;
        await harness.NextIntervalAsync();
        // The read runs to its 10 second timeout, and the next one takes 5 seconds, so the good readings are 2 minutes
        // 15 seconds apart
        harness.Time.Advance(TimeSpan.FromSeconds(10));
        await harness.FailReadAsync(new TimeoutException("No temperature reading"));
        await harness.NextIntervalAsync();
        harness.Time.Advance(TimeSpan.FromSeconds(5));

        await harness.ReadAsync(33.4);

        Assert.AreEqual(off, harness.Control.Current);
        Assert.IsFalse(harness.Relay.IsOn);
    }

    [TestMethod]
    public async Task RefusedRequest_LeavesTheOverrideInForce()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(30);
        var on = harness.Control.SetOverride(OverrideMode.On, 60).Override;

        var result = harness.Control.SetOverride(OverrideMode.Off, 60);

        Assert.IsFalse(result.Success);
        Assert.AreEqual(on, result.Override);
        Assert.AreEqual(on, harness.Tracker.GetSnapshot().Override);
        Assert.IsTrue(harness.Relay.IsOn);
    }

    // ── Auto ─────────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task Auto_EndsAnOnOverride_AndTheThresholdsSwitchTheRelayAtOnce()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(40);
        harness.Control.SetOverride(OverrideMode.On, 240);

        var result = harness.Control.SetOverride(OverrideMode.Auto, null);

        Assert.IsTrue(result.Success);
        Assert.IsEmpty(result.Errors);
        Assert.IsNull(result.Override);
        Assert.IsNull(harness.Tracker.GetSnapshot().Override);
        Assert.IsFalse(harness.Relay.IsOn);
        Assert.IsFalse(harness.HeatLed.IsOn);
        Assert.AreEqual(new RelayEvent(harness.Time.GetUtcNow().UtcDateTime, IsOn: false, TemperatureF: 40), harness.Tracker.GetSnapshot().RecentEvents[0]);
    }

    [TestMethod]
    public async Task Auto_EndsAnOffOverride_AndTurnsHeatBackOnAtOnce_WhenCold()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(33.5);
        harness.Control.SetOverride(OverrideMode.Off, 240);
        Assert.IsFalse(harness.Relay.IsOn);

        Assert.IsTrue(harness.Control.SetOverride(OverrideMode.Auto, null).Success);

        Assert.IsTrue(harness.Relay.IsOn);
        Assert.IsNull(harness.Control.Current);
    }

    [TestMethod]
    [DataRow((object?)null)]
    [DataRow(0)]
    [DataRow(100_000)]
    public async Task Auto_SucceedsWithNothingOverridden_WhateverTheMinutes(int? minutes)
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(30);

        var result = harness.Control.SetOverride(OverrideMode.Auto, minutes);

        Assert.IsTrue(result.Success);
        Assert.IsEmpty(result.Errors);
        Assert.IsNull(result.Override);
        Assert.IsTrue(harness.Relay.IsOn);
        Assert.AreEqual(1, harness.Relay.TurnOffCount);
    }

    // ── Validation ───────────────────────────────────────────────────────────

    [TestMethod]
    [DataRow(OverrideMode.On, null)]
    [DataRow(OverrideMode.On, 0)]
    [DataRow(OverrideMode.On, 721)]
    [DataRow(OverrideMode.Off, null)]
    [DataRow(OverrideMode.Off, -1)]
    [DataRow(OverrideMode.Off, 721)]
    public async Task InvalidMinutes_AreRefused_AndChangeNothing(string mode, int? minutes)
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(35);

        var result = harness.Control.SetOverride(mode, minutes);

        Assert.IsFalse(result.Success);
        Assert.Contains("minutes must be a whole number from 1 to 720", Assert.ContainsSingle(result.Errors));
        Assert.IsNull(harness.Control.Current);
        Assert.IsNull(harness.Tracker.GetSnapshot().Override);
        Assert.AreEqual(0, harness.Relay.TurnOnCount);
        Assert.AreEqual(1, harness.Relay.TurnOffCount);
    }

    [TestMethod]
    [DataRow(OverrideMode.On, 1)]
    [DataRow(OverrideMode.On, 720)]
    [DataRow(OverrideMode.Off, 1)]
    [DataRow(OverrideMode.Off, 720)]
    public async Task MinutesAtTheLimits_AreAccepted(string mode, int minutes)
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(35);
        var now = harness.Time.GetUtcNow().UtcDateTime;

        var result = harness.Control.SetOverride(mode, minutes);

        Assert.IsTrue(result.Success);
        Assert.AreEqual(new HeaterOverride(mode, now, now.AddMinutes(minutes)), result.Override);
    }

    [TestMethod]
    [DataRow((string?)null)]
    [DataRow("")]
    [DataRow("ON")]
    [DataRow("heat")]
    public async Task InvalidMode_IsRefused(string? mode)
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(35);

        var result = harness.Control.SetOverride(mode, 60);

        Assert.IsFalse(result.Success);
        Assert.Contains("mode must be", Assert.ContainsSingle(result.Errors));
        Assert.IsNull(harness.Control.Current);
        Assert.AreEqual(0, harness.Relay.TurnOnCount);
    }

    // ── Expiry ───────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task On_ExpiresAtEndsAt_AndTheThresholdsTakeOverAtOnce()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(40);
        var endsAt = harness.Control.SetOverride(OverrideMode.On, 2).Override!.EndsAt;
        await harness.NextIntervalAsync();
        await harness.ReadAsync(40);
        Assert.IsTrue(harness.Relay.IsOn);

        // Reaching EndsAt, with the loop waiting on its next reading rather than acting on one
        await harness.NextIntervalAsync();

        Assert.AreEqual(endsAt, harness.Time.GetUtcNow().UtcDateTime);
        Assert.IsNull(harness.Control.Current);
        Assert.IsNull(harness.Tracker.GetSnapshot().Override);
        Assert.IsFalse(harness.Relay.IsOn);
        Assert.AreEqual(new RelayEvent(endsAt, IsOn: false, TemperatureF: 40), harness.Tracker.GetSnapshot().RecentEvents[0]);
    }

    [TestMethod]
    public async Task Off_Expires_AndTurnsHeatBackOnAtOnce_WhenCold()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(33.5);
        harness.Control.SetOverride(OverrideMode.Off, 1);
        Assert.IsFalse(harness.Relay.IsOn);

        await harness.NextIntervalAsync();

        Assert.IsNull(harness.Control.Current);
        Assert.IsTrue(harness.Relay.IsOn);
    }

    [TestMethod]
    public async Task ReplacingAnOverride_SwitchesAtOnce_AndTheEarlierOnesExpiryDoesNotEndIt()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(33.5);
        harness.Control.SetOverride(OverrideMode.On, 2);
        await harness.NextIntervalAsync();
        await harness.ReadAsync(33.5);

        var off = harness.Control.SetOverride(OverrideMode.Off, 10).Override!;

        Assert.IsFalse(harness.Relay.IsOn);
        Assert.AreEqual(harness.Time.GetUtcNow().UtcDateTime.AddMinutes(10), off.EndsAt);

        // Past the "on" override's end, and on to a minute before its own: the "off" that replaced it still holds
        for (var minute = 2; minute < 11; minute++)
        {
            await harness.NextIntervalAsync();
            await harness.ReadAsync(33.5);
            Assert.AreEqual(off, harness.Control.Current);
            Assert.IsFalse(harness.Relay.IsOn);
        }

        await harness.NextIntervalAsync();

        Assert.AreEqual(off.EndsAt, harness.Time.GetUtcNow().UtcDateTime);
        Assert.IsNull(harness.Control.Current);
        Assert.IsTrue(harness.Relay.IsOn);
    }

    // ── No control loop restart ──────────────────────────────────────────────

    [TestMethod]
    public async Task Overrides_SwitchTheRelayWithoutRestartingTheControlLoop_OrDroppingTheRelay()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(30);
        await harness.NextIntervalAsync();
        var requests = harness.Temperature.Requests;

        // Into an override, out of it, and into one again, all while the heat is on
        Assert.IsTrue(harness.Control.SetOverride(OverrideMode.On, 60).Success);
        Assert.IsTrue(harness.Control.SetOverride(OverrideMode.Auto, null).Success);
        Assert.IsTrue(harness.Control.SetOverride(OverrideMode.On, 60).Success);

        // A restart would have abandoned the pending reading, re-initialized the pins and turned the relay off
        Assert.AreEqual(requests, harness.Temperature.Requests);
        CollectionAssert.AreEqual(new[] { 26 }, harness.Relay.InitializedPins);
        Assert.AreEqual(1, harness.Relay.TurnOffCount); // only the startup turn-off
        Assert.AreEqual(1, harness.HeatLed.TurnOffCount);
        Assert.AreEqual(0, harness.SystemLed.TurnOffCount);
        Assert.IsTrue(harness.Relay.IsOn);
        Assert.HasCount(1, harness.Tracker.GetSnapshot().RecentEvents);

        // The loop carries on with the reading it was already waiting for
        await harness.ReadAsync(40);

        Assert.IsTrue(harness.Relay.IsOn);
        Assert.AreEqual(requests, harness.Temperature.Requests);
        CollectionAssert.AreEqual(new[] { 26 }, harness.Relay.InitializedPins);
    }

    [TestMethod]
    public async Task Override_IsKeptThroughAThresholdEditsRestart_AndTakesHoldAgainAtOnce()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(40);
        var on = harness.Control.SetOverride(OverrideMode.On, 60).Override;

        harness.Configuration["TempThresholdOffDegF"] = "38";
        harness.Configuration.Reload();
        await harness.Temperature.WaitForReadAsync();

        // Back on before the restarted loop's first reading
        CollectionAssert.AreEqual(new[] { 26, 26 }, harness.Relay.InitializedPins);
        Assert.AreEqual(on, harness.Control.Current);
        Assert.IsTrue(harness.Relay.IsOn);
    }

    // ── Loop not running, and restarts ───────────────────────────────────────

    [TestMethod]
    public async Task On_BeforeTheLoopStarts_IsRefused_WithoutTouchingTheRelay()
    {
        await using var harness = new ServiceHarness();

        var result = harness.Control.SetOverride(OverrideMode.On, 60);

        Assert.IsFalse(result.Success);
        Assert.Contains("isn't running", Assert.ContainsSingle(result.Errors));
        Assert.IsNull(harness.Control.Current);
        Assert.AreEqual(0, harness.Relay.TurnOnCount);
    }

    [TestMethod]
    public async Task Stop_TurnsHeatOff_EndsTheOverride_AndNoLaterOverrideSwitchesTheRelay()
    {
        await using var harness = new ServiceHarness();
        await harness.StartAsync();
        await harness.ReadAsync(40);
        harness.Control.SetOverride(OverrideMode.On, 60);

        await harness.StopAsync();

        Assert.IsFalse(harness.Relay.IsOn);
        Assert.IsNull(harness.Tracker.GetSnapshot().Override);
        var result = harness.Control.SetOverride(OverrideMode.On, 60);
        Assert.IsFalse(result.Success);
        Assert.IsFalse(harness.Relay.IsOn);
        Assert.IsTrue(harness.Control.SetOverride(OverrideMode.Auto, null).Success);
    }

    [TestMethod]
    public async Task PowerLoss_WithAnOverrideInForce_ComesBackFollowingTheThresholds()
    {
        var directory = Directory.CreateTempSubdirectory("tank-override-").FullName;
        try
        {
            var dataFile = Path.Combine(directory, "relay-events.json");
            string savedWithOverrideInForce;
            await using (var before = new ServiceHarness(dataFile))
            {
                await before.StartAsync();
                await before.ReadAsync(40);
                Assert.IsTrue(before.Control.SetOverride(OverrideMode.On, 720).Success);
                savedWithOverrideInForce = File.ReadAllText(dataFile);
            }
            // A power loss leaves the file as it was with the override in force, not as the clean stop left it
            File.WriteAllText(dataFile, savedWithOverrideInForce);

            await using var after = new ServiceHarness(dataFile);
            var restored = after.Tracker.GetSnapshot();
            Assert.IsTrue(restored.RelayIsOn);
            Assert.IsNull(restored.Override);
            await after.StartAsync();
            await after.ReadAsync(40);

            Assert.IsNull(after.Control.Current);
            Assert.IsFalse(after.Relay.IsOn);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
