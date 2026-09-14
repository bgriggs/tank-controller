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
    public ScriptedTemperature Temperature { get; } = new();
    public SignalingTimeProvider Time { get; } = new();
    public StatusTracker Tracker { get; }
    public Service Service { get; }

    public ServiceHarness()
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
        Tracker = new StatusTracker(timeProvider: Time);
        Service = new Service(Configuration, NullLoggerFactory.Instance, Relay, Temperature, Tracker, Time, SystemLed, HeatLed);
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

    /// <summary>Stops the service, answering any pending reading so the loop can observe cancellation.</summary>
    public async Task StopAsync()
    {
        var stopping = Service.StopAsync(CancellationToken.None);
        Temperature.Supply(null);
        await stopping.WaitAsync(SignalExtensions.SignalTimeout);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        Service.Dispose();
        Tracker.Dispose();
    }
}
