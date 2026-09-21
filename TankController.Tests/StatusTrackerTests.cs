using System.Text.Json;
using Microsoft.Extensions.Time.Testing;

namespace TankController.Tests;

[TestClass]
public sealed class StatusTrackerTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider time = new(Start);
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "TankController.Tests", Guid.NewGuid().ToString("N"));

    private string DataFile => Path.Combine(tempDir, "data", "relay-events.json");

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(tempDir))
            Directory.Delete(tempDir, recursive: true);
    }

    private StatusTracker CreateTracker(bool persist = false) => new(persist ? DataFile : null, timeProvider: time);

    private void WritePersistedState(bool relayIsOn, double? lastTemperatureF, params RelayEvent[] events)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DataFile)!);
        File.WriteAllText(DataFile, JsonSerializer.Serialize(new { RelayIsOn = relayIsOn, LastTemperatureF = lastTemperatureF, Events = events }));
    }

    // ── State ────────────────────────────────────────────────────────────────

    [TestMethod]
    public void NewTracker_ReportsNoTemperatureEventsOrRuntime()
    {
        using var tracker = CreateTracker();

        var snapshot = tracker.GetSnapshot();

        Assert.IsNull(snapshot.CurrentTemperatureF);
        Assert.IsFalse(snapshot.RelayIsOn);
        Assert.IsEmpty(snapshot.RecentEvents);
        Assert.AreEqual(0.0, snapshot.MonthlyOnHours);
        Assert.AreEqual(0.0, snapshot.MonthlyOnPercent);
        Assert.AreEqual(Start.UtcDateTime, snapshot.AsOf);
    }

    [TestMethod]
    public void UpdateTemperature_IsReportedInSnapshot()
    {
        using var tracker = CreateTracker();

        tracker.UpdateTemperature(31.4);

        Assert.AreEqual(31.4, tracker.GetSnapshot().CurrentTemperatureF);
    }

    [TestMethod]
    public void RecordRelayOn_WhenOff_RecordsTransition()
    {
        using var tracker = CreateTracker();

        tracker.RecordRelayOn(33.5);

        var snapshot = tracker.GetSnapshot();
        Assert.IsTrue(snapshot.RelayIsOn);
        Assert.AreEqual(new RelayEvent(Start.UtcDateTime, IsOn: true, 33.5), Assert.ContainsSingle(snapshot.RecentEvents));
    }

    [TestMethod]
    public void RecordRelayOn_WhenAlreadyOn_IsIgnored()
    {
        using var tracker = CreateTracker();
        tracker.RecordRelayOn(33);
        time.Advance(TimeSpan.FromMinutes(1));

        tracker.RecordRelayOn(32);

        Assert.HasCount(1, tracker.GetSnapshot().RecentEvents);
    }

    [TestMethod]
    public void RecordRelayOn_WithTemperatureUnknown_RecordsNull()
    {
        using var tracker = CreateTracker();

        tracker.RecordRelayOn(temperatureF: null);

        Assert.AreEqual(new RelayEvent(Start.UtcDateTime, IsOn: true, TemperatureF: null), Assert.ContainsSingle(tracker.GetSnapshot().RecentEvents));
    }

    [TestMethod]
    public void SetOverride_IsReportedInSnapshot_AndRaisesChanged()
    {
        using var tracker = CreateTracker();
        var changes = 0;
        tracker.Changed += () => changes++;
        var heaterOverride = new HeaterOverride(OverrideMode.Off, Start.UtcDateTime, Start.UtcDateTime.AddHours(4));

        tracker.SetOverride(heaterOverride);

        Assert.AreEqual(heaterOverride, tracker.GetSnapshot().Override);
        tracker.SetOverride(null);
        Assert.IsNull(tracker.GetSnapshot().Override);
        Assert.AreEqual(2, changes);
    }

    [TestMethod]
    public void RecordRelayOff_WhenAlreadyOff_IsIgnored()
    {
        using var tracker = CreateTracker();

        tracker.RecordRelayOff(40);

        var snapshot = tracker.GetSnapshot();
        Assert.IsFalse(snapshot.RelayIsOn);
        Assert.IsEmpty(snapshot.RecentEvents);
    }

    [TestMethod]
    public void RecentEvents_AreNewestFirst_AndCappedAt100()
    {
        using var tracker = CreateTracker();
        for (var i = 0; i < 150; i++)
        {
            if (i % 2 == 0)
                tracker.RecordRelayOn(33);
            else
                tracker.RecordRelayOff(37);
            time.Advance(TimeSpan.FromMinutes(1));
        }

        var events = tracker.GetSnapshot().RecentEvents;

        Assert.HasCount(100, events);
        Assert.AreEqual(Start.UtcDateTime.AddMinutes(149), events[0].Timestamp);
        Assert.AreEqual(Start.UtcDateTime.AddMinutes(50), events[^1].Timestamp);
    }

    // ── Monthly runtime ──────────────────────────────────────────────────────

    [TestMethod]
    public void Changed_IsRaisedForTemperatureAndRelayChanges_ButNotDuplicates()
    {
        using var tracker = CreateTracker();
        var changes = 0;
        tracker.Changed += () => changes++;

        tracker.UpdateTemperature(33);
        tracker.RecordRelayOn(33);
        tracker.RecordRelayOn(33);
        tracker.RecordRelayOff(37);
        tracker.RecordRelayOff(37);

        Assert.AreEqual(3, changes);
    }

    [TestMethod]
    public void MonthlyRuntime_SumsCompletedOnPeriods()
    {
        using var tracker = CreateTracker();
        tracker.RecordRelayOn(33);
        time.Advance(TimeSpan.FromHours(2));
        tracker.RecordRelayOff(37);
        time.Advance(TimeSpan.FromHours(1));
        tracker.RecordRelayOn(33);
        time.Advance(TimeSpan.FromHours(1.5));
        tracker.RecordRelayOff(37);
        time.Advance(TimeSpan.FromHours(3));

        var snapshot = tracker.GetSnapshot();

        Assert.AreEqual(3.5, snapshot.MonthlyOnHours);
        Assert.AreEqual(0.5, snapshot.MonthlyOnPercent); // 3.5 h of 720 h
    }

    [TestMethod]
    public void MonthlyRuntime_IncludesOngoingOnPeriod()
    {
        using var tracker = CreateTracker();
        tracker.RecordRelayOn(33);
        time.Advance(TimeSpan.FromHours(5));

        Assert.AreEqual(5.0, tracker.GetSnapshot().MonthlyOnHours);
    }

    [TestMethod]
    public void MonthlyRuntime_IsCappedAtWindow_WhenOnSinceBeforeIt()
    {
        using var tracker = CreateTracker();
        tracker.RecordRelayOn(33);
        time.Advance(TimeSpan.FromDays(40));

        var snapshot = tracker.GetSnapshot();

        Assert.AreEqual(720.0, snapshot.MonthlyOnHours);
        Assert.AreEqual(100.0, snapshot.MonthlyOnPercent);
    }

    [TestMethod]
    public void MonthlyRuntime_CountsOnlyPortionInsideWindow()
    {
        using var tracker = CreateTracker();
        tracker.RecordRelayOn(33);
        time.Advance(TimeSpan.FromDays(2));
        tracker.RecordRelayOff(37);
        time.Advance(TimeSpan.FromDays(29));

        var snapshot = tracker.GetSnapshot();

        // Window opened one day into the two-day on period.
        Assert.AreEqual(24.0, snapshot.MonthlyOnHours);
        Assert.AreEqual(3.3, snapshot.MonthlyOnPercent);
    }

    [TestMethod]
    public void MonthlyRuntime_IgnoresPeriodsEndedBeforeWindow()
    {
        using var tracker = CreateTracker();
        tracker.RecordRelayOn(33);
        time.Advance(TimeSpan.FromHours(1));
        tracker.RecordRelayOff(37);
        time.Advance(TimeSpan.FromDays(31));

        Assert.AreEqual(0.0, tracker.GetSnapshot().MonthlyOnHours);
    }

    [TestMethod]
    public void MonthlyRuntime_InfersOnAtWindowStart_WhenOldestEventInWindowIsOff()
    {
        WritePersistedState(relayIsOn: false, lastTemperatureF: 40, new RelayEvent(Start.UtcDateTime.AddDays(-10), IsOn: false, 37));
        using var tracker = CreateTracker(persist: true);

        var snapshot = tracker.GetSnapshot();

        Assert.AreEqual(480.0, snapshot.MonthlyOnHours);
        Assert.AreEqual(66.7, snapshot.MonthlyOnPercent);
    }

    // ── Clock behind the newest event (Pi without a real-time clock) ─────────

    [TestMethod]
    public void RecordRelayOff_WhenClockIsBehindNewestEvent_StampsAtNewestEvent()
    {
        var lastOn = Start.UtcDateTime.AddMinutes(30);
        WritePersistedState(relayIsOn: true, lastTemperatureF: 33, new RelayEvent(lastOn, IsOn: true, 33));
        using var tracker = CreateTracker(persist: true);

        tracker.RecordRelayOff(temperatureF: null);

        var snapshot = tracker.GetSnapshot();
        Assert.AreEqual(new RelayEvent(lastOn, IsOn: false, TemperatureF: null), snapshot.RecentEvents[0]);
        Assert.AreEqual(0.0, snapshot.MonthlyOnHours);
    }

    [TestMethod]
    public void MonthlyRuntime_DoesNotCountNegativeTime_WhenOngoingPeriodStartsAfterNow()
    {
        WritePersistedState(
            relayIsOn: false,
            lastTemperatureF: 37,
            new RelayEvent(Start.UtcDateTime.AddMinutes(30), IsOn: true, 33),
            new RelayEvent(Start.UtcDateTime.AddMinutes(40), IsOn: false, 37));
        using var tracker = CreateTracker(persist: true);

        tracker.RecordRelayOn(33);

        // Only the completed 10-minute period counts; the ongoing one is stamped 40 minutes ahead of the clock.
        Assert.AreEqual(0.2, tracker.GetSnapshot().MonthlyOnHours);
    }

    // ── Persistence ──────────────────────────────────────────────────────────

    [TestMethod]
    public void Persistence_RestoresStateInNewInstance()
    {
        RelayEvent[] expectedEvents;
        using (var tracker = CreateTracker(persist: true))
        {
            tracker.UpdateTemperature(33);
            tracker.RecordRelayOn(33);
            time.Advance(TimeSpan.FromHours(2));
            tracker.UpdateTemperature(37);
            tracker.RecordRelayOff(37);
            time.Advance(TimeSpan.FromMinutes(1));
            tracker.UpdateTemperature(38.5);
            expectedEvents = [.. tracker.GetSnapshot().RecentEvents];
        }

        using var restored = CreateTracker(persist: true);
        var snapshot = restored.GetSnapshot();

        Assert.IsFalse(snapshot.RelayIsOn);
        Assert.AreEqual(38.5, snapshot.CurrentTemperatureF); // flushed by Dispose
        CollectionAssert.AreEqual(expectedEvents, snapshot.RecentEvents.ToArray());
        Assert.AreEqual(2.0, snapshot.MonthlyOnHours);
    }

    [TestMethod]
    public void Persistence_RestoresRelayOnState_WithoutDuplicatingEvent()
    {
        using (var tracker = CreateTracker(persist: true))
            tracker.RecordRelayOn(33);

        using var restored = CreateTracker(persist: true);
        restored.RecordRelayOn(32);

        var snapshot = restored.GetSnapshot();
        Assert.IsTrue(snapshot.RelayIsOn);
        Assert.HasCount(1, snapshot.RecentEvents);
    }

    [TestMethod]
    public void Persistence_RestoresRelayOffEventWithUnknownTemperature()
    {
        using (var tracker = CreateTracker(persist: true))
        {
            tracker.RecordRelayOn(33);
            time.Advance(TimeSpan.FromMinutes(5));
            tracker.RecordRelayOff(temperatureF: null);
        }

        using var restored = CreateTracker(persist: true);
        var snapshot = restored.GetSnapshot();

        Assert.IsFalse(snapshot.RelayIsOn);
        Assert.AreEqual(new RelayEvent(Start.UtcDateTime.AddMinutes(5), IsOn: false, TemperatureF: null), snapshot.RecentEvents[0]);
    }

    [TestMethod]
    public void Persistence_DoesNotSaveTheOverride()
    {
        using (var tracker = CreateTracker(persist: true))
        {
            tracker.SetOverride(new HeaterOverride(OverrideMode.On, Start.UtcDateTime, Start.UtcDateTime.AddHours(12)));
            tracker.RecordRelayOn(40);
            Assert.DoesNotContain("override", File.ReadAllText(DataFile), StringComparison.OrdinalIgnoreCase);
        }

        using var restored = CreateTracker(persist: true);

        Assert.IsNull(restored.GetSnapshot().Override);
        Assert.IsTrue(restored.GetSnapshot().RelayIsOn);
    }

    [TestMethod]
    public void Save_CreatesDataDirectory_AndLeavesNoTempFile()
    {
        using var tracker = CreateTracker(persist: true);

        tracker.RecordRelayOn(33);

        Assert.IsTrue(File.Exists(DataFile));
        Assert.IsFalse(File.Exists(DataFile + ".tmp"));
    }

    [TestMethod]
    public void Load_CorruptFile_StartsFresh()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DataFile)!);
        File.WriteAllText(DataFile, "{ not json");

        using var tracker = CreateTracker(persist: true);

        var snapshot = tracker.GetSnapshot();
        Assert.IsFalse(snapshot.RelayIsOn);
        Assert.IsNull(snapshot.CurrentTemperatureF);
        Assert.IsEmpty(snapshot.RecentEvents);
    }

    [TestMethod]
    public void Load_KeepsOnlyMostRecent2000Events()
    {
        var events = Enumerable.Range(0, 2_100)
            .Select(i => new RelayEvent(Start.UtcDateTime.AddMinutes(i - 2_100), IsOn: i % 2 == 0, 33))
            .ToArray();
        WritePersistedState(relayIsOn: false, lastTemperatureF: null, events);

        // Dispose re-saves whatever was loaded.
        CreateTracker(persist: true).Dispose();

        using var saved = JsonDocument.Parse(File.ReadAllText(DataFile));
        var savedEvents = saved.RootElement.GetProperty("Events");
        Assert.AreEqual(2_000, savedEvents.GetArrayLength());
        Assert.AreEqual(events[100].Timestamp, savedEvents[0].GetProperty("Timestamp").GetDateTime());
    }
}
