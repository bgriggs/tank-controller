using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static System.FormattableString;

namespace TankController;

/// <summary>The modes an override request can ask for. An override in force is only ever <see cref="On"/> or <see cref="Off"/>.</summary>
public static class OverrideMode
{
    public const string On = "on";
    public const string Off = "off";
    public const string Auto = "auto";
}

/// <summary>The sensors a reading can come from, as the status names them.</summary>
public static class ReadingSource
{
    public const string Tanks = "tanks";
    public const string Outside = "outside";
}

/// <summary>An override in force: the relay is held on or off until <see cref="EndsAt"/>, whatever the thresholds say. Times are UTC.</summary>
public sealed record HeaterOverride(string Mode, DateTime StartedAt, DateTime EndsAt);

/// <summary>
/// Outcome of an override request. <see cref="Override"/> is the override in force afterwards, or null when the
/// thresholds are in charge; a refused request leaves it as it was.
/// </summary>
internal sealed record OverrideResult(bool Success, IReadOnlyList<string> Errors, HeaterOverride? Override);

/// <summary>
/// Switches the relay and heat LED: by the thresholds, unless an override holds the relay on or off for a while. The
/// control loop reports each round of readings here and override requests arrive from MQTT, so everything that decides
/// the relay's state happens under one lock.
/// <para>
/// The reading acted on is the main sensor's while it's current, else the fallback sensor's, against the same
/// thresholds. Which RuuviTag is which is set in appsettings.json, which makes the Outside
/// sensor the main one and the Tanks sensor the fallback. With neither current the heat goes on until one returns, because a reading that has stopped is no
/// reason to leave the tanks unheated.
/// </para>
/// <para>
/// Starting or ending an override switches the relay straight to its new state. Unlike a threshold edit it doesn't
/// restart the control loop, so the relay never drops in passing. Overrides are held in memory only: after a restart
/// the thresholds are in charge, and they still protect the tanks.
/// </para>
/// </summary>
internal sealed class HeaterControl : IDisposable
{
    /// <summary>
    /// An "off" override ends when the reading in force reaches this, and can't start at or below it. A constant rather
    /// than a setting, because it's the one thing an override may not be used to disable.
    /// </summary>
    public const double FreezeFloorF = 33;
    public const int MinMinutes = 1;
    public const int MaxMinutes = 720;

    // The timer is never armed for less, so a deadline that keeps coming round can't make it spin
    private static readonly TimeSpan MinTimerDue = TimeSpan.FromSeconds(1);

    private readonly IRelayControl relay;
    private readonly ILedControl heatLed;
    private readonly StatusTracker status;
    private readonly TimeProvider time;
    private readonly ITimer deadlineTimer;
    private readonly object sync = new();

    // Set while the control loop runs, which is when the relay's pin is ready to switch
    private bool running;
    private double onThresholdF;
    private double offThresholdF;
    private TimeSpan readingStaleAfter;

    // The latest reading from each sensor, kept when a read fails
    private SensorReading? main;
    private SensorReading? fallback;

    // What the status and log call each sensor, set when the loop starts
    private string mainName = ReadingSource.Tanks;
    private string fallbackName = ReadingSource.Outside;

    // From the loop starting until its first round of readings, when neither sensor having a current reading isn't a
    // failure yet, just a loop that hasn't read them
    private bool awaitingFirstRound;
    private long startedAt;

    private string? sourceShown;
    private ActiveOverride? active;

    private ILogger Logger { get; }

    public HeaterControl(IRelayControl relay, [FromKeyedServices("HeatLed")] ILedControl heatLed, StatusTracker status,
        TimeProvider time, ILoggerFactory loggerFactory)
    {
        this.relay = relay;
        this.heatLed = heatLed;
        this.status = status;
        this.time = time;
        Logger = loggerFactory.CreateLogger(GetType().Name);
        // One timer, armed for the next thing to happen without a reading arriving
        deadlineTimer = time.CreateTimer(_ => OnDeadlineTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>The override in force, or null when the thresholds are in charge.</summary>
    public HeaterOverride? Current
    {
        get
        {
            lock (sync)
            {
                return active?.Override;
            }
        }
    }

    /// <summary>
    /// Called by the control loop once the relay is initialized and off. From here an override switches the relay
    /// directly, and one already in force, kept through a threshold edit's restart, takes hold again at once.
    /// <paramref name="readTimeout"/> is the longest a reading can take before it gives up. <paramref name="mainName"/>
    /// and <paramref name="fallbackName"/> are what the status and log call the two sensors.
    /// </summary>
    public void Start(double onThresholdF, double offThresholdF, TimeSpan readingInterval, TimeSpan readTimeout,
        string mainName = ReadingSource.Tanks, string fallbackName = ReadingSource.Outside)
    {
        lock (sync)
        {
            this.mainName = mainName;
            this.fallbackName = fallbackName;
            this.onThresholdF = onThresholdF;
            this.offThresholdF = offThresholdF;
            // A reading stays current through one round that misses it. A round is the interval plus up to two reads,
            // the main sensor and then the fallback, each of which can run to the timeout.
            readingStaleAfter = (readingInterval + readTimeout * 2) * 2;
            running = true;
            startedAt = time.GetTimestamp();
            awaitingFirstRound = true;
            Evaluate();
        }
    }

    /// <summary>
    /// Called by the control loop as it stops: switches the relay off, and overrides stop switching it until the loop
    /// starts again. An override in force is kept, so a threshold edit's restart doesn't end it.
    /// </summary>
    public void Stop()
    {
        lock (sync)
        {
            running = false;
            relay.TurnOff();
            status.RecordRelayOff(InForce()?.ValueF);
            heatLed.TurnOff();
        }
    }

    /// <summary>
    /// Called once the service has stopped for good. Overrides are held in memory only, so one in force ends here and the
    /// final status shows the thresholds in charge, as they will be when the service starts again. Nothing switches the
    /// relay after this, even if the control loop failed without stopping cleanly.
    /// </summary>
    public void Shutdown()
    {
        lock (sync)
        {
            running = false;
            if (active is not null)
                End("the service is stopping");
            deadlineTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Acts on a round of readings from the control loop: the main sensor's, and the fallback sensor's when the loop read
    /// it. Null for a sensor that gave nothing, failed or wasn't read.
    /// </summary>
    public void ApplyReadings(double? mainF, double? fallbackF)
    {
        lock (sync)
        {
            var at = time.GetTimestamp();
            var atUtc = time.GetUtcNow().UtcDateTime;
            if (mainF is { } mainValue)
                main = new SensorReading(mainName, mainValue, at, atUtc);
            if (fallbackF is { } fallbackValue)
                fallback = new SensorReading(fallbackName, fallbackValue, at, atUtc);
            awaitingFirstRound = false;
            Evaluate();
        }
    }

    /// <summary>
    /// Starts, replaces or ends an override. <paramref name="minutes"/> is ignored for <see cref="OverrideMode.Auto"/>;
    /// null stands for a missing value or one that isn't a whole number. A refused request changes nothing, and neither
    /// does one that throws because the relay or heat LED couldn't be switched.
    /// </summary>
    public OverrideResult SetOverride(string? mode, int? minutes)
    {
        lock (sync)
        {
            if (mode == OverrideMode.Auto)
            {
                // Succeeds with nothing overridden too, so a "back to normal" button never fails for no reason
                if (active is not null)
                {
                    End("ended by request");
                    try
                    {
                        Evaluate();
                    }
                    catch (Exception ex)
                    {
                        // The override has ended, which is the safe state; the loop moves the relay at its next reading
                        Logger.LogError(ex, "Failed to switch the relay after ending the override; the control loop tries again at its next reading");
                    }
                }
                return new OverrideResult(true, [], null);
            }

            // Worked out once, so the reading that allows "off" is the one the override is then held and watched on
            var reading = InForce();
            var startingUp = StartingUp();
            var errors = new List<string>();
            if (mode is not (OverrideMode.On or OverrideMode.Off))
                errors.Add($"mode must be \"{OverrideMode.On}\", \"{OverrideMode.Off}\" or \"{OverrideMode.Auto}\"");
            if (minutes is not (>= MinMinutes and <= MaxMinutes))
                errors.Add($"minutes must be a whole number from {MinMinutes} to {MaxMinutes}");

            if (errors.Count == 0 && !running)
                errors.Add("Heater control isn't running; try again shortly");
            else if (errors.Count == 0 && mode == OverrideMode.Off && ReasonToRefuseOff(reading) is { } refusal)
                errors.Add(refusal);

            if (errors.Count > 0)
                return new OverrideResult(false, errors, active?.Override);

            Begin(mode!, minutes!.Value, reading, startingUp);
            return new OverrideResult(true, [], active!.Override);
        }
    }

    public void Dispose() => deadlineTimer.Dispose();

    /// <summary>The reading acted on: the main sensor's while it's current, else the fallback sensor's, else none.</summary>
    private SensorReading? InForce() => IsCurrent(main) ? main : IsCurrent(fallback) ? fallback : null;

    private bool IsCurrent(SensorReading? reading) =>
        reading is not null && time.GetElapsedTime(reading.At) < readingStaleAfter;

    /// <summary>True until the loop's first round of readings, for as long as a reading could take to go stale.</summary>
    private bool StartingUp() => awaitingFirstRound && time.GetElapsedTime(startedAt) < readingStaleAfter;

    /// <summary>
    /// Brings everything into line with the readings, the time and any override: which reading is in force, whether the
    /// override has ended, and where the relay should be. Runs on each round of readings, on the timer, and when the loop
    /// starts, so a reading going stale is acted on when it does, not whenever the next round finishes.
    /// </summary>
    private void Evaluate()
    {
        // Worked out once and used throughout, the timer included. Working them out again for the timer, a moment later,
        // could find a deadline just passed and leave nothing armed for it, with the relay set for a reading that has
        // since gone stale.
        var reading = InForce();
        var startingUp = StartingUp();
        try
        {
            ShowReading(reading);
            if (active is { } current && ReasonToEnd(current, reading) is { } reason)
                End(reason);

            if (!running)
                return;
            if (active is not null)
                Hold(reading);
            // Just started: the loop's first round decides, as it always has, rather than a reading from before a restart
            else if (startingUp)
                return;
            else if (reading is not null)
                FollowThresholds(reading);
            else
                SwitchOn("no temperature from either sensor", temperatureF: null);
        }
        finally
        {
            ArmTimer(reading, startingUp);
        }
    }

    /// <summary>Turning the heat off must never let the tanks freeze, so it needs a current reading above the floor.</summary>
    private static string? ReasonToRefuseOff(SensorReading? reading)
    {
        if (reading is null)
            return "The tank temperature isn't known, so the heat can't be turned off; try again once a sensor is read";
        // One decimal: the sensor's conversion to Fahrenheit leaves float noise like 32.00000000000001
        if (reading.ValueF <= FreezeFloorF)
            return Invariant($"The {reading.Source} sensor reads {reading.ValueF:0.0}F, at or below the {FreezeFloorF}F freeze floor, so the heat can't be turned off");
        return null;
    }

    private string? ReasonToEnd(ActiveOverride current, SensorReading? reading)
    {
        if (time.GetElapsedTime(current.StartedTimestamp) >= current.Duration)
            return "expired";
        if (current.Override.Mode != OverrideMode.Off)
            return null;
        // Holding the heat off needs the same as turning it off: a current reading, above the floor
        if (reading is null)
            return "neither sensor is reading, so the freeze floor can't be checked";
        if (reading.ValueF <= FreezeFloorF)
            return Invariant($"the {reading.Source} sensor reached {reading.ValueF:0.0}F, at or below the {FreezeFloorF}F freeze floor");
        return null;
    }

    /// <param name="reading">The reading in force when the request was checked, which the override is held and watched on.</param>
    /// <param name="startingUp">Whether the loop was still waiting for its first round when the request was checked.</param>
    private void Begin(string mode, int minutes, SensorReading? reading, bool startingUp)
    {
        var previous = active;
        var relayWasOn = relay.IsOn;
        var now = time.GetUtcNow().UtcDateTime;
        // Whole seconds for the status; the timer runs from the moment it actually started
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));
        var duration = TimeSpan.FromMinutes(minutes);
        var started = new ActiveOverride(new HeaterOverride(mode, now, now + duration), time.GetTimestamp(), duration);

        active = started;
        try
        {
            Hold(reading);
        }
        catch
        {
            // Put everything back, so a request that fails has changed nothing: whatever was in charge before stays in
            // charge, with the relay as it was. Its timer and the status haven't been touched yet.
            active = previous;
            PutRelayBack(relayWasOn, reading);
            throw;
        }

        ArmTimer(reading, startingUp);
        // Published once the relay has moved, so no status shows the override in force with the relay not yet switched.
        // Replacing an override with the opposite one can still show the old one with the new relay state, briefly: the
        // next status, published straight after, puts it right.
        status.SetOverride(started.Override);
        Logger.LogInformation("Override {Mode} for {Minutes} minutes, until {EndsAt:u}", mode, minutes, started.Override.EndsAt);
    }

    /// <summary>
    /// Ends the override in force. The caller then hands the relay to the reading in force, or to heat when there's none;
    /// the override ends whether or not the relay can follow.
    /// </summary>
    private void End(string reason)
    {
        var ended = active!.Override;
        active = null;
        Logger.LogInformation("Override {Mode} ended: {Reason}", ended.Mode, reason);
        // Published before the relay moves. The thresholds in charge with the relay as the override left it is a state the
        // status can show anyway; the override still in force with the relay already moved never is.
        status.SetOverride(null);
    }

    /// <summary>
    /// Arms the timer for the next thing to change without a reading arriving: the override expiring, the reading in force
    /// going stale, or the loop's start-up allowance running out. A read that fails or hangs never gets here with a
    /// reading, so none of these can wait for one. With nothing pending, as when the heat is on for want of any reading,
    /// the timer is disarmed until a reading or request arms it again.
    /// <para>
    /// <paramref name="reading"/> and <paramref name="startingUp"/> are what the caller acted on, not worked out afresh:
    /// if a deadline has passed since, it's due at once (the one second floor), and the next pass acts on it. That pass
    /// can't repeat this: it turns the heat on, leaving nothing pending, or moves to the other sensor.
    /// </para>
    /// </summary>
    private void ArmTimer(SensorReading? reading, bool startingUp)
    {
        TimeSpan? due = null;
        if (active is { } current)
            due = Sooner(due, current.Duration - time.GetElapsedTime(current.StartedTimestamp));
        if (reading is not null)
            due = Sooner(due, readingStaleAfter - time.GetElapsedTime(reading.At));
        if (running && startingUp)
            due = Sooner(due, readingStaleAfter - time.GetElapsedTime(startedAt));

        // Timed on the monotonic clock rather than by EndsAt, so a clock correction can't stretch an override
        if (due is { } next)
            deadlineTimer.Change(next > MinTimerDue ? next : MinTimerDue, Timeout.InfiniteTimeSpan);
        else
            deadlineTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private static TimeSpan Sooner(TimeSpan? due, TimeSpan candidate) => due is { } existing && existing < candidate ? existing : candidate;

    private void OnDeadlineTimer()
    {
        try
        {
            lock (sync)
            {
                Evaluate();
            }
        }
        catch (Exception ex)
        {
            // An exception escaping a timer callback would stop the whole service. The timer has been armed again by
            // then, and the control loop's next reading acts on everything too.
            Logger.LogError(ex, "Failed to act on the heater control's timer");
        }
    }

    /// <summary>Publishes the reading in force, and logs when it moves from one sensor to the other or to neither.</summary>
    private void ShowReading(SensorReading? reading)
    {
        var source = reading?.Source;
        if (source != sourceShown)
        {
            if (reading is null)
                Logger.LogWarning("Neither the {Main} nor the {Fallback} sensor has a current reading; the heat goes on until one does", mainName, fallbackName);
            else if (ReferenceEquals(reading, main))
                Logger.LogInformation("Acting on the {Main} sensor", mainName);
            else
                Logger.LogWarning("The {Main} sensor has no current reading; acting on the {Fallback} sensor instead", mainName, fallbackName);
            sourceShown = source;
        }
        status.UpdateReadingInForce(source, reading?.ValueF, reading?.AtUtc);
    }

    private void Hold(SensorReading? reading)
    {
        if (!running)
            return;

        if (active!.Override.Mode == OverrideMode.On)
            SwitchOn($"override on until {active.Override.EndsAt:u}", reading?.ValueF);
        else
            SwitchOff($"override off until {active.Override.EndsAt:u}", reading?.ValueF);
    }

    /// <summary>
    /// Returns the relay to how it was after a failed override. A failure here is logged, not thrown, so the original
    /// failure is the one reported.
    /// </summary>
    private void PutRelayBack(bool wasOn, SensorReading? reading)
    {
        try
        {
            if (wasOn)
                SwitchOn("put back after a failed override", reading?.ValueF);
            else
                SwitchOff("put back after a failed override", reading?.ValueF);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to put the relay back after a failed override");
        }
    }

    private void FollowThresholds(SensorReading reading)
    {
        var readingF = reading.ValueF;
        // Turn on relay if temperature is at or below the on threshold
        if (readingF <= onThresholdF)
            SwitchOn($"{readingF} <= {onThresholdF} ({reading.Source})", readingF);
        // Turn off relay if temperature is above the off threshold. Only checked when the on condition is false, so an
        // off threshold set below the on threshold can't toggle the relay.
        else if (readingF > offThresholdF)
            SwitchOff($"{readingF} > {offThresholdF} ({reading.Source})", readingF);
    }

    /// <param name="temperatureF">The reading in force, recorded with the relay event; null when there's none.</param>
    private void SwitchOn(string reason, double? temperatureF)
    {
        var wasOn = relay.IsOn;
        relay.TurnOn();
        // Record right after switching, so an LED failure can't leave the status out of step with the relay
        status.RecordRelayOn(temperatureF);
        heatLed.TurnOn();
        if (!wasOn)
            Logger.LogInformation($"Relay turned on: {reason}");
    }

    private void SwitchOff(string reason, double? temperatureF)
    {
        var wasOn = relay.IsOn;
        relay.TurnOff();
        status.RecordRelayOff(temperatureF);
        heatLed.TurnOff();
        if (wasOn)
            Logger.LogInformation($"Relay turned off: {reason}");
    }

    /// <param name="At">When it was taken, on the monotonic clock that decides whether it's current.</param>
    /// <param name="AtUtc">When it was taken, for the status.</param>
    private sealed record SensorReading(string Source, double ValueF, long At, DateTime AtUtc);

    /// <param name="StartedTimestamp">When it started, on the monotonic clock that times it.</param>
    private sealed record ActiveOverride(HeaterOverride Override, long StartedTimestamp, TimeSpan Duration);
}
