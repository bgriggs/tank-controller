using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace TankController.Tests;

/// <summary>
/// Runs <see cref="Service"/> against fakes. Each step waits for the loop to reach a known idle point
/// (waiting on a reading or on its interval delay), so assertions never race the background loop.
/// </summary>
internal sealed class ServiceHarness : IAsyncDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    public IConfigurationRoot Configuration { get; }
    public FakeRelay Relay { get; } = new();
    public FakeLed SystemLed { get; } = new();
    public FakeLed HeatLed { get; } = new();
    public ScriptedTemperature Temperature { get; } = new(tanksSensorId: 31);
    public FakeDcSystem DcSystem { get; } = new();
    public SignalingTimeProvider Time { get; } = new();
    public StatusTracker Tracker { get; }
    public HeaterControl Control { get; }
    public Service Service { get; }

    /// <param name="dataFilePath">Where the status tracker persists its state, or null to keep it in memory.</param>
    public ServiceHarness(string? dataFilePath = null)
    {
        Configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CerboIP"] = "10.1.2.3",
                ["SensorVRMInstance"] = "31",
                ["TempCheckIntervalMs"] = "60000",
                ["TempThresholdDegF"] = "34",
                ["TempThresholdOffDegF"] = "36",
                ["RelayGPIOPin"] = "26",
                ["HeatOnLed"] = "23",
                ["SystemRunningLed"] = "24",
            })
            .Build();
        Tracker = new StatusTracker(dataFilePath, timeProvider: Time);
        Control = new HeaterControl(Relay, HeatLed, Tracker, Time, NullLoggerFactory.Instance);
        Service = new Service(Configuration, NullLoggerFactory.Instance, Relay, Temperature, DcSystem, Tracker, Control, Time, SystemLed, HeatLed);
    }

    /// <summary>Starts the service and waits for it to request its first reading.</summary>
    public async Task StartAsync()
    {
        await Service.StartAsync(CancellationToken.None);
        await Temperature.WaitForReadAsync();
    }

    /// <summary>Answers the pending reading and waits for the loop to finish acting on it.</summary>
    public async Task ReadAsync(double? temperatureF)
    {
        Temperature.Supply(temperatureF);
        await Time.WaitForDelayAsync();
    }

    /// <summary>Fails the pending reading and waits for the loop to finish handling the error.</summary>
    public async Task FailReadAsync(Exception exception)
    {
        Temperature.Fail(exception);
        await Time.WaitForDelayAsync();
    }

    /// <summary>Lets one interval elapse and waits for the loop to request the next reading.</summary>
    public async Task NextIntervalAsync()
    {
        Time.Advance(Interval);
        await Temperature.WaitForReadAsync();
    }

    /// <summary>Stops the service and waits for the loop to shut down, canceling any pending reading.</summary>
    public async Task StopAsync()
    {
        await Service.StopAsync(CancellationToken.None).WaitAsync(SignalExtensions.SignalTimeout);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        Service.Dispose();
        Control.Dispose();
        Tracker.Dispose();
    }
}
