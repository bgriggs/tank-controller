using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace TankController;

/// <summary>
/// A single relay on/off transition with the temperature at the time, or <c>null</c> when it isn't known
/// (the relay was switched off at startup after an unclean stop).
/// </summary>
public sealed record RelayEvent(DateTime Timestamp, bool IsOn, double? TemperatureF);

/// <summary>
/// Point-in-time snapshot returned to the web dashboard. <see cref="Override"/> is the override in force, or null when
/// the thresholds are in charge. <see cref="TemperatureSource"/> is the sensor whose reading is acted on, "tanks" or
/// "outside", and <see cref="TemperatureReadAt"/> when that reading was taken; both are null when neither sensor has a
/// current reading, and <see cref="CurrentTemperatureF"/> is then the last value.
/// </summary>
public sealed record StatusSnapshot(
    double? CurrentTemperatureF,
    bool RelayIsOn,
    IReadOnlyList<RelayEvent> RecentEvents,
    double MonthlyOnHours,
    double MonthlyOnPercent,
    DateTime AsOf,
    HeaterOverride? Override,
    string? TemperatureSource,
    DateTime? TemperatureReadAt);

/// <summary>
/// Thread-safe store for current temperature, relay state, the override in force and historical relay events.
/// Written by <see cref="Service"/> and <see cref="HeaterControl"/>, and read by the /api/status endpoint and MQTT.
/// State is persisted to disk and restored on startup when a <paramref name="dataFilePath"/> is supplied.
/// </summary>
public sealed class StatusTracker : IDisposable
{
    private readonly object _lock = new();
    private double? _currentTemperatureF;
    private bool _relayIsOn;
    // Held in memory only, like the override itself: after a restart the thresholds are in charge
    private HeaterOverride? _override;
    // In memory only too: after a restart nothing is current until the sensors are read again
    private string? _temperatureSource;
    private DateTime? _temperatureReadAt;

    // Ordered oldest-first; capped at MaxStoredEvents to bound memory use.
    // 2 000 events covers > 30 days at one toggle per minute – well beyond real usage.
    private readonly LinkedList<RelayEvent> _events = new();
    private const int MaxStoredEvents  = 2_000;
    private const int MaxDisplayEvents = 100;
    private static readonly TimeSpan MonthlyWindow = TimeSpan.FromDays(30);

    private readonly string? _dataFilePath;
    private readonly ILogger<StatusTracker>? _logger;
    private readonly TimeProvider _timeProvider;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
    };

    /// <param name="dataFilePath">
    ///   Path to the JSON persistence file. Pass <c>null</c> (default) to run without persistence,
    ///   which is the default used by unit tests.
    /// </param>
    /// <param name="logger">Optional logger for load/save diagnostics.</param>
    /// <param name="timeProvider">Clock used to timestamp events; defaults to <see cref="TimeProvider.System"/>.</param>
    public StatusTracker(string? dataFilePath = null, ILogger<StatusTracker>? logger = null, TimeProvider? timeProvider = null)
    {
        _dataFilePath = dataFilePath;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;

        if (_dataFilePath is not null)
            Load();
    }

    // ── Writer API (called from the control loop, and through HeaterControl from MQTT and timer threads) ──

    /// <summary>Raised after the temperature is updated or the relay state changes, outside the lock.</summary>
    public event Action? Changed;

    public void UpdateTemperature(double temperatureF)
    {
        lock (_lock) _currentTemperatureF = temperatureF;
        Changed?.Invoke();
    }

    /// <summary>
    /// Sets the reading the controller acts on: which sensor it came from, its value and when it was taken. With no
    /// source, neither sensor has a current reading, and the temperature is left as the last value. Raises
    /// <see cref="Changed"/> only when something changed.
    /// </summary>
    public void UpdateReadingInForce(string? source, double? temperatureF, DateTime? readAt)
    {
        var changed = false;
        lock (_lock)
        {
            var value = source is null ? _currentTemperatureF : temperatureF;
            if (source != _temperatureSource || readAt != _temperatureReadAt || value != _currentTemperatureF)
            {
                _temperatureSource = source;
                _temperatureReadAt = readAt;
                _currentTemperatureF = value;
                changed = true;
            }
        }
        if (changed)
            Changed?.Invoke();
    }

    /// <summary>
    /// Records a relay-on transition only when the relay was previously off. Pass <c>null</c> when the temperature at
    /// the time isn't known: an override switched the relay on before the first reading, or neither sensor is reading.
    /// </summary>
    public void RecordRelayOn(double? temperatureF)
    {
        lock (_lock)
        {
            if (_relayIsOn) return;
            _relayIsOn = true;
            Append(new RelayEvent(_timeProvider.GetUtcNow().UtcDateTime, IsOn: true, temperatureF));
        }
        Save(); // snapshot taken inside Save(); I/O outside the lock
        Changed?.Invoke();
    }

    /// <summary>
    /// Records a relay-off transition only when the relay was previously on. Pass <c>null</c> when the
    /// temperature at the time isn't known.
    /// </summary>
    public void RecordRelayOff(double? temperatureF)
    {
        lock (_lock)
        {
            if (!_relayIsOn) return;
            _relayIsOn = false;
            Append(new RelayEvent(_timeProvider.GetUtcNow().UtcDateTime, IsOn: false, temperatureF));
        }
        Save();
        Changed?.Invoke();
    }

    /// <summary>Sets the override in force, or <c>null</c> when the thresholds are in charge. Not persisted.</summary>
    public void SetOverride(HeaterOverride? heaterOverride)
    {
        lock (_lock) _override = heaterOverride;
        Changed?.Invoke();
    }

    // ── Reader API (called from HTTP request threads) ────────────────────────

    public StatusSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            var now = _timeProvider.GetUtcNow().UtcDateTime;
            var (onHours, onPercent) = CalculateMonthlyOnTime(now);

            // Return events newest-first for the dashboard table
            var recent = _events.Reverse().Take(MaxDisplayEvents).ToList();

            return new StatusSnapshot(
                _currentTemperatureF,
                _relayIsOn,
                recent,
                onHours,
                onPercent,
                now,
                _override,
                _temperatureSource,
                _temperatureReadAt);
        }
    }

    // ── IDisposable — flush latest temperature on clean shutdown ─────────────

    public void Dispose() => Save();

    // ── Persistence ──────────────────────────────────────────────────────────

    private void Load()
    {
        if (!File.Exists(_dataFilePath))
        {
            _logger?.LogInformation("No persisted state found at {Path}; starting fresh", _dataFilePath);
            return;
        }

        try
        {
            var json = File.ReadAllText(_dataFilePath!);
            var state = JsonSerializer.Deserialize<PersistedState>(json, JsonOpts);
            if (state is null) return;

            // Load() is called from the constructor before the object is exposed
            // to other threads, so no lock is needed here.
            _relayIsOn           = state.RelayIsOn;
            _currentTemperatureF = state.LastTemperatureF;

            foreach (var ev in state.Events.OrderBy(e => e.Timestamp))
            {
                _events.AddLast(ev);
                if (_events.Count > MaxStoredEvents)
                    _events.RemoveFirst();
            }

            _logger?.LogInformation(
                "Loaded {Count} relay events from {Path} (relay was {State})",
                _events.Count, _dataFilePath, _relayIsOn ? "ON" : "OFF");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not load persisted state from {Path}; starting fresh", _dataFilePath);
        }
    }

    /// <summary>
    /// Atomically persists current state.
    /// Takes a snapshot under the lock, then writes outside the lock so callers
    /// are never blocked by disk I/O.
    /// </summary>
    private void Save()
    {
        if (_dataFilePath is null) return;

        // Snapshot while holding the lock; serialize and flush outside.
        PersistedState state;
        lock (_lock)
        {
            state = new PersistedState(
                RelayIsOn:        _relayIsOn,
                LastTemperatureF: _currentTemperatureF,
                Events:           [.. _events]);
        }

        try
        {
            var dir = Path.GetDirectoryName(_dataFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var json   = JsonSerializer.Serialize(state, JsonOpts);
            var tmpPath = _dataFilePath + ".tmp";

            File.WriteAllText(tmpPath, json);
            // Rename is atomic on POSIX (ext4) — protects against partial writes on power loss
            File.Move(tmpPath, _dataFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to save state to {Path}", _dataFilePath);
        }
    }

    // ── Internals ────────────────────────────────────────────────────────────

    private void Append(RelayEvent ev)
    {
        // The Pi has no real-time clock, so after a power loss its clock can start behind the newest saved
        // event until time sync catches up. Keep events in order so the runtime calculation stays correct.
        if (_events.Last is { } newest && ev.Timestamp < newest.Value.Timestamp)
            ev = ev with { Timestamp = newest.Value.Timestamp };

        _events.AddLast(ev);
        if (_events.Count > MaxStoredEvents)
            _events.RemoveFirst();
    }

    private (double OnHours, double OnPercent) CalculateMonthlyOnTime(DateTime now)
    {
        var windowStart = now - MonthlyWindow;

        // Determine relay state at the start of the window from the most recent
        // event that occurred BEFORE the window.
        var lastBefore = _events.LastOrDefault(e => e.Timestamp < windowStart);

        bool stateAtWindowStart;
        if (lastBefore is not null)
            stateAtWindowStart = lastBefore.IsOn;
        else
        {
            // No prior event; infer from the first event inside the window (its
            // state is the result of a transition, so the prior state was opposite).
            var firstInside = _events.FirstOrDefault(e => e.Timestamp >= windowStart);
            stateAtWindowStart = firstInside is not null ? !firstInside.IsOn : _relayIsOn;
        }

        var windowEvents = _events
            .Where(e => e.Timestamp >= windowStart)
            .OrderBy(e => e.Timestamp);

        double totalSeconds = 0;
        DateTime? onSince = stateAtWindowStart ? windowStart : null;

        foreach (var ev in windowEvents)
        {
            if (ev.IsOn && onSince is null)
                onSince = ev.Timestamp;
            else if (!ev.IsOn && onSince is not null)
            {
                totalSeconds += (ev.Timestamp - onSince.Value).TotalSeconds;
                onSince = null;
            }
        }

        // An event can be stamped ahead of the clock (see Append); don't count negative time.
        if (onSince is not null && now > onSince.Value)
            totalSeconds += (now - onSince.Value).TotalSeconds;

        return (
            Math.Round(totalSeconds / 3_600.0, 1),
            Math.Round(totalSeconds / MonthlyWindow.TotalSeconds * 100.0, 1));
    }

    // ── Serialization model ──────────────────────────────────────────────────

    private sealed class PersistedState
    {
        public bool RelayIsOn { get; set; }
        public double? LastTemperatureF { get; set; }
        public RelayEvent[] Events { get; set; } = [];

        // Parameterless ctor required by System.Text.Json for class-based models.
        public PersistedState() { }

        public PersistedState(bool RelayIsOn, double? LastTemperatureF, RelayEvent[] Events)
        {
            this.RelayIsOn        = RelayIsOn;
            this.LastTemperatureF = LastTemperatureF;
            this.Events           = Events;
        }
    }
}
