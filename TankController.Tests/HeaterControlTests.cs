using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;

namespace TankController.Tests;

/// <summary>
/// <see cref="HeaterControl"/> on its own, with a clock whose deadline timer fires only when the test fires it, to reach
/// what a clock that fires on time can't: the timer firing early, for a deadline since moved, or never. Thresholds are
/// on at or below 34F and off above 36F. Readings are a minute apart and each read can take 10 seconds, the Tanks sensor
/// and then the fallback, so a reading goes stale after 2 minutes 40 seconds.
/// </summary>
[TestClass]
public sealed class HeaterControlTests
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(160);

    private readonly FakeRelay relay = new();
    private readonly FakeLed heatLed = new();
    private readonly ManualTimeProvider time = new();
    private readonly StatusTracker status;
    private readonly HeaterControl control;

    public HeaterControlTests()
    {
        status = new StatusTracker(timeProvider: time);
        control = new HeaterControl(relay, heatLed, status, time, NullLoggerFactory.Instance);
    }

    private ManualTimer Timer => Assert.ContainsSingle(time.Timers);

    [TestCleanup]
    public void Cleanup()
    {
        control.Dispose();
        status.Dispose();
    }

    private void Start() => control.Start(34, 36, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(10));

    // ── The timer ────────────────────────────────────────────────────────────

    [TestMethod]
    public void TimerFiringEarly_KeepsTheOverride_AndWaitsOutTheRest()
    {
        Start();
        control.ApplyReadings(40, null);
        control.SetOverride(OverrideMode.On, 10);
        time.Advance(TimeSpan.FromMinutes(2));
        control.ApplyReadings(40, null);
        // Due when this reading goes stale, before the override ends
        Assert.AreEqual(StaleAfter, Timer.DueTime);
        time.Advance(TimeSpan.FromMinutes(1));

        Timer.Fire();

        Assert.IsNotNull(control.Current);
        Assert.IsTrue(relay.IsOn);
        Assert.AreEqual(StaleAfter - TimeSpan.FromMinutes(1), Timer.DueTime);

        // Readings every minute up to a minute before the end
        for (var minute = 4; minute <= 9; minute++)
        {
            time.Advance(TimeSpan.FromMinutes(1));
            control.ApplyReadings(40, null);
        }
        Assert.AreEqual(TimeSpan.FromMinutes(1), Timer.DueTime);
        time.Advance(TimeSpan.FromMinutes(1));
        Timer.Fire();

        // Expired, with a current reading for the thresholds to follow
        Assert.IsNull(control.Current);
        Assert.IsNull(status.GetSnapshot().Override);
        Assert.IsFalse(relay.IsOn);
    }

    [TestMethod]
    public void TimerFiringForAReplacedOverride_DoesNotEndTheNewOne()
    {
        Start();
        control.ApplyReadings(40, null);
        control.SetOverride(OverrideMode.On, 2);
        time.Advance(TimeSpan.FromMinutes(1));
        control.ApplyReadings(40, null);
        var off = control.SetOverride(OverrideMode.Off, 10).Override;
        time.Advance(TimeSpan.FromMinutes(1));

        // Where the "on" override would have ended
        Timer.Fire();

        Assert.AreEqual(off, control.Current);
        Assert.IsFalse(relay.IsOn);
        // Re-armed for when the reading goes stale, which comes before the "off" override expires
        Assert.AreEqual(StaleAfter - TimeSpan.FromMinutes(1), Timer.DueTime);
    }

    [TestMethod]
    public void Timer_IsArmedForWhenTheReadingInForceGoesStale_AndLaterReadingsPutThatBack()
    {
        Start();
        control.ApplyReadings(40, null);
        control.SetOverride(OverrideMode.Off, 240);
        Assert.AreEqual(StaleAfter, Timer.DueTime);

        time.Advance(TimeSpan.FromMinutes(1));
        control.ApplyReadings(39, null);

        Assert.AreEqual(StaleAfter, Timer.DueTime);
    }

    [TestMethod]
    public void Timer_WithNoReadingInForce_IsArmedOnlyForTheOverridesEnd()
    {
        Start();
        control.ApplyReadings(40, null);
        control.SetOverride(OverrideMode.On, 240);
        time.Advance(StaleAfter);

        Timer.Fire();

        Assert.IsNull(status.GetSnapshot().TemperatureSource);
        Assert.AreEqual(TimeSpan.FromMinutes(240) - StaleAfter, Timer.DueTime);
    }

    [TestMethod]
    public void Timer_WithTheHeatOnForWantOfAReading_IsDisarmed_SoItCantSpin()
    {
        Start();
        control.ApplyReadings(null, null);

        Assert.IsTrue(relay.IsOn);
        Assert.IsNull(Timer.DueTime);
    }

    // ── A deadline passing partway through a pass ────────────────────────────
    //
    // Each pass reads the clock more than once. Here every read moves it a millisecond, and the pass starts half a
    // millisecond before a deadline, so the deadline passes partway through: as a timer that fires a moment early, or a
    // round of readings that lands just before it, would make it.

    private static readonly TimeSpan JustBefore = TimeSpan.FromTicks(5_000);
    private static readonly TimeSpan MinTimerDue = TimeSpan.FromSeconds(1);

    [TestMethod]
    public void ReadingGoingStaleMidPass_LeavesTheTimerArmed_AndTheNextPassTurnsTheHeatOn()
    {
        Start();
        control.ApplyReadings(40, null);
        time.Advance(StaleAfter - JustBefore);
        time.StepPerTimestamp = TimeSpan.FromMilliseconds(1);

        Timer.Fire();

        // Acted on the reading while it was current, and still armed to notice it going stale, not disarmed with the
        // relay off and nothing watching
        Assert.IsFalse(relay.IsOn);
        Assert.AreEqual(ReadingSource.Tanks, status.GetSnapshot().TemperatureSource);
        Assert.AreEqual(MinTimerDue, Timer.DueTime);

        time.StepPerTimestamp = TimeSpan.Zero;
        time.Advance(MinTimerDue);
        Timer.Fire();

        Assert.IsTrue(relay.IsOn);
        Assert.IsNull(status.GetSnapshot().TemperatureSource);
        Assert.IsNull(Timer.DueTime);
    }

    [TestMethod]
    public void OffOverrideStartedAsItsReadingGoesStale_IsWatched_AndTheNextPassEndsIt()
    {
        Start();
        control.ApplyReadings(40, null);
        time.Advance(StaleAfter - JustBefore);
        time.StepPerTimestamp = TimeSpan.FromMilliseconds(1);

        Assert.IsTrue(control.SetOverride(OverrideMode.Off, 720).Success);

        // Watched on the reading it was allowed on, not left until its end, 12 hours away, holding the heat off unwatched
        Assert.IsFalse(relay.IsOn);
        Assert.AreEqual(MinTimerDue, Timer.DueTime);

        time.StepPerTimestamp = TimeSpan.Zero;
        time.Advance(MinTimerDue);
        Timer.Fire();

        Assert.IsNull(control.Current);
        Assert.IsTrue(relay.IsOn);
    }

    [TestMethod]
    public void StartUpAllowanceRunningOutMidPass_LeavesTheTimerArmed_AndTheNextPassTurnsTheHeatOn()
    {
        Start();
        time.Advance(StaleAfter - JustBefore);
        time.StepPerTimestamp = TimeSpan.FromMilliseconds(1);

        Timer.Fire();

        // Still starting up when the pass began, so it waited, but it's armed to stop waiting
        Assert.IsFalse(relay.IsOn);
        Assert.AreEqual(MinTimerDue, Timer.DueTime);

        time.StepPerTimestamp = TimeSpan.Zero;
        time.Advance(MinTimerDue);
        Timer.Fire();

        Assert.IsTrue(relay.IsOn);
    }

    // ── Readings and their sources ───────────────────────────────────────────

    [TestMethod]
    public void OffRefusedAtTheFloor_GivesTheReadingToOneDecimal_WhateverTheCulture()
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            Start();
            // As the sensor's conversion to Fahrenheit can leave it
            control.ApplyReadings(32.00000000000001, null);

            var error = Assert.ContainsSingle(control.SetOverride(OverrideMode.Off, 60).Errors);

            Assert.Contains("reads 32.0F", error);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [TestMethod]
    public void ReadingsFromBothSensors_ActOnTheTanksSensor()
    {
        Start();

        control.ApplyReadings(40, 20);

        Assert.IsFalse(relay.IsOn);
        var snapshot = status.GetSnapshot();
        Assert.AreEqual(ReadingSource.Tanks, snapshot.TemperatureSource);
        Assert.AreEqual(40.0, snapshot.CurrentTemperatureF);
        Assert.AreEqual(time.GetUtcNow().UtcDateTime, snapshot.TemperatureReadAt);
    }

    [TestMethod]
    public void OutsideReading_IsActedOnOnlyOnceTheTanksReadingIsStale()
    {
        Start();
        control.ApplyReadings(40, null);
        time.Advance(TimeSpan.FromMinutes(1));
        control.ApplyReadings(null, 30);
        Assert.AreEqual(ReadingSource.Tanks, status.GetSnapshot().TemperatureSource);
        Assert.IsFalse(relay.IsOn);
        var outsideReadAt = time.GetUtcNow().UtcDateTime;
        time.Advance(StaleAfter - TimeSpan.FromMinutes(1));

        Timer.Fire();

        var snapshot = status.GetSnapshot();
        Assert.AreEqual(ReadingSource.Outside, snapshot.TemperatureSource);
        Assert.AreEqual(30.0, snapshot.CurrentTemperatureF);
        Assert.AreEqual(outsideReadAt, snapshot.TemperatureReadAt);
        Assert.IsTrue(relay.IsOn);
        Assert.AreEqual(new RelayEvent(time.GetUtcNow().UtcDateTime, IsOn: true, TemperatureF: 30), snapshot.RecentEvents[0]);
    }

    [TestMethod]
    public void NeitherSensorReading_TurnsTheHeatOn_WhenTheLastOneGoesStale_WithoutAWordFromTheLoop()
    {
        Start();
        control.ApplyReadings(40, null);
        Assert.IsFalse(relay.IsOn);
        time.Advance(StaleAfter);

        // Reads that fail or hang never reach the heater control, so only the timer can notice
        Timer.Fire();

        Assert.IsTrue(relay.IsOn);
        var snapshot = status.GetSnapshot();
        Assert.IsNull(snapshot.TemperatureSource);
        Assert.IsNull(snapshot.TemperatureReadAt);
        // The value stays as the last one, as it always has
        Assert.AreEqual(40.0, snapshot.CurrentTemperatureF);
        Assert.AreEqual(new RelayEvent(time.GetUtcNow().UtcDateTime, IsOn: true, TemperatureF: null), snapshot.RecentEvents[0]);
    }

    [TestMethod]
    public void StartingUp_WaitsForTheFirstRound_ThenTurnsTheHeatOnIfNeitherSensorReads()
    {
        Start();
        Assert.IsFalse(relay.IsOn);
        Assert.AreEqual(StaleAfter, Timer.DueTime);

        control.ApplyReadings(null, null);

        Assert.IsTrue(relay.IsOn);
    }

    [TestMethod]
    public void StartingUp_TurnsTheHeatOnIfTheFirstRoundNeverArrives()
    {
        Start();
        time.Advance(StaleAfter);

        Timer.Fire();

        Assert.IsTrue(relay.IsOn);
    }

    // ── Backstops, when the timer never fires ────────────────────────────────

    [TestMethod]
    public void Expiry_WhenTheTimerNeverFires_TheNextReadingEndsIt()
    {
        Start();
        control.ApplyReadings(40, null);
        control.SetOverride(OverrideMode.On, 1);
        time.Advance(TimeSpan.FromMinutes(1));

        control.ApplyReadings(40, null);

        Assert.IsNull(control.Current);
        Assert.IsNull(status.GetSnapshot().Override);
        Assert.IsFalse(relay.IsOn);
    }

    [TestMethod]
    public void Off_WhenTheTimerNeverFires_ARoundWithNoReadingEndsItOnceTheLastIsStale_AndTheHeatComesOn()
    {
        Start();
        control.ApplyReadings(35, null);
        control.SetOverride(OverrideMode.Off, 240);
        time.Advance(TimeSpan.FromMinutes(1));
        control.ApplyReadings(null, null);
        Assert.IsNotNull(control.Current);
        time.Advance(StaleAfter - TimeSpan.FromMinutes(1));

        control.ApplyReadings(null, null);

        Assert.IsNull(control.Current);
        Assert.IsTrue(relay.IsOn);
    }

    // ── While the loop isn't running ─────────────────────────────────────────

    [TestMethod]
    public void ReadingWhileTheLoopIsStopped_DoesNotSwitchTheRelay()
    {
        Start();
        control.Stop();
        var turnOns = relay.TurnOnCount;

        control.ApplyReadings(20, null);
        control.ApplyReadings(null, null);

        Assert.IsFalse(relay.IsOn);
        Assert.AreEqual(turnOns, relay.TurnOnCount);
    }

    [TestMethod]
    public void ExpiryWhileTheLoopIsStopped_EndsTheOverride_WithoutSwitchingTheRelay()
    {
        Start();
        control.ApplyReadings(30, null);
        control.SetOverride(OverrideMode.On, 1);
        control.Stop();
        var turnOns = relay.TurnOnCount;
        time.Advance(TimeSpan.FromMinutes(1));

        Timer.Fire();

        Assert.IsNull(control.Current);
        Assert.IsNull(status.GetSnapshot().Override);
        Assert.IsFalse(relay.IsOn);
        Assert.AreEqual(turnOns, relay.TurnOnCount);
    }

    [TestMethod]
    public void Start_EndsAnOverrideThatExpiredDuringARestart_WithoutSwitchingItOnFirst()
    {
        Start();
        control.ApplyReadings(40, null);
        control.SetOverride(OverrideMode.On, 1);
        control.Stop();
        var turnOns = relay.TurnOnCount;
        time.Advance(TimeSpan.FromMinutes(1));

        Start();

        Assert.IsNull(control.Current);
        Assert.IsFalse(relay.IsOn);
        Assert.AreEqual(turnOns, relay.TurnOnCount);
    }

    [TestMethod]
    public void Start_EndsAnOffOverrideWhoseReadingWentStaleDuringARestart_AndTheFirstRoundDecides()
    {
        Start();
        control.ApplyReadings(35, null);
        control.SetOverride(OverrideMode.Off, 240);
        control.Stop();
        time.Advance(StaleAfter);

        Start();

        Assert.IsNull(control.Current);
        Assert.IsFalse(relay.IsOn);

        control.ApplyReadings(null, null);

        Assert.IsTrue(relay.IsOn);
    }

    // ── Status ───────────────────────────────────────────────────────────────

    [TestMethod]
    [DataRow(40.0, OverrideMode.On)]
    [DataRow(33.5, OverrideMode.Off)]
    public void Status_NeverShowsAnOverrideTheRelayDisagreesWith_WhileOneStartsOrEnds(double temperatureF, string mode)
    {
        Start();
        control.ApplyReadings(temperatureF, null);
        var seen = new List<StatusSnapshot>();
        status.Changed += () => seen.Add(status.GetSnapshot());

        control.SetOverride(mode, 60);
        control.SetOverride(OverrideMode.Auto, null);

        // Each start and end moved the relay, so each published at least twice
        Assert.IsGreaterThanOrEqualTo(4, seen.Count);
        foreach (var snapshot in seen)
        {
            if (snapshot.Override is { } shown)
                Assert.AreEqual(shown.Mode == OverrideMode.On, snapshot.RelayIsOn, $"override {shown.Mode} shown with the relay {(snapshot.RelayIsOn ? "on" : "off")}");
        }
    }

    // ── Switching failures ───────────────────────────────────────────────────

    [TestMethod]
    public void FailingToSwitch_WhenStartingAnOverride_ChangesNothing()
    {
        Start();
        control.ApplyReadings(40, null);
        var armed = Timer.DueTime;
        heatLed.FailTurnOn = true;

        Assert.ThrowsExactly<IOException>(() => control.SetOverride(OverrideMode.On, 60));

        Assert.IsNull(control.Current);
        Assert.IsNull(status.GetSnapshot().Override);
        Assert.AreEqual(armed, Timer.DueTime);
        // The relay had switched before the LED failed, and is put back
        Assert.IsFalse(relay.IsOn);
        Assert.IsFalse(status.GetSnapshot().RelayIsOn);
    }

    [TestMethod]
    public void FailingToSwitch_WhenReplacingAnOverride_LeavesTheEarlierOneInForce()
    {
        Start();
        control.ApplyReadings(40, null);
        var on = control.SetOverride(OverrideMode.On, 60).Override;
        time.Advance(TimeSpan.FromMinutes(5));
        control.ApplyReadings(40, null);
        var armed = Timer.DueTime;
        relay.FailTurnOff = true;

        Assert.ThrowsExactly<IOException>(() => control.SetOverride(OverrideMode.Off, 240));

        Assert.AreEqual(on, control.Current);
        Assert.AreEqual(on, status.GetSnapshot().Override);
        Assert.IsTrue(relay.IsOn);
        // The timer is only re-armed once the new override has taken hold
        Assert.AreEqual(armed, Timer.DueTime);

        relay.FailTurnOff = false;
        time.Advance(TimeSpan.FromMinutes(54));
        control.ApplyReadings(40, null);
        time.Advance(TimeSpan.FromMinutes(1));
        Timer.Fire();
        Assert.IsNull(control.Current);
        Assert.IsFalse(relay.IsOn);
    }

    [TestMethod]
    public void FailingToSwitch_WhenEndingAnOverride_StillEndsIt()
    {
        Start();
        control.ApplyReadings(40, null);
        control.SetOverride(OverrideMode.On, 60);
        relay.FailTurnOff = true;

        var result = control.SetOverride(OverrideMode.Auto, null);

        // The thresholds are the safe state, so they're back in charge even though the relay couldn't follow yet
        Assert.IsTrue(result.Success);
        Assert.IsNull(control.Current);
        Assert.IsNull(status.GetSnapshot().Override);
        Assert.IsTrue(relay.IsOn);

        relay.FailTurnOff = false;
        control.ApplyReadings(40, null);

        Assert.IsFalse(relay.IsOn);
    }

    [TestMethod]
    public void ExceptionInTheTimerCallback_DoesNotEscapeIt_AndTheTimerStaysArmed()
    {
        Start();
        control.ApplyReadings(40, null);
        control.SetOverride(OverrideMode.On, 1);
        status.Changed += () => throw new InvalidOperationException("status subscriber failed");
        time.Advance(TimeSpan.FromMinutes(1));

        // A real timer would take the whole service down with an exception that escapes
        Timer.Fire();

        Assert.IsNull(control.Current);
        Assert.AreEqual(StaleAfter - TimeSpan.FromMinutes(1), Timer.DueTime);
    }
}
