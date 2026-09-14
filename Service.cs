using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace TankController;

internal class Service : BackgroundService
{
    private readonly IConfiguration configuration;
    private readonly IRelayControl relayControl;
    private readonly ITemperature temperatureSource;
    private readonly ILedControl systemLed;
    private readonly ILedControl heatLed;
    private readonly StatusTracker statusTracker;
    private readonly TimeProvider timeProvider;

    private ILogger Logger { get; }

    public Service(IConfiguration configuration, ILoggerFactory loggerFactory, IRelayControl relayControl, ITemperature temperatureSource,
        StatusTracker statusTracker, TimeProvider timeProvider,
        [FromKeyedServices("SystemLed")] ILedControl systemLed,
        [FromKeyedServices("HeatLed")] ILedControl heatLed)
    {
        this.configuration = configuration;
        this.relayControl = relayControl;
        this.temperatureSource = temperatureSource;
        this.statusTracker = statusTracker;
        this.timeProvider = timeProvider;
        this.systemLed = systemLed;
        this.heatLed = heatLed;
        Logger = loggerFactory.CreateLogger(GetType().Name);
    }


    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            using var restartCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);

            var changeToken = ((IConfigurationRoot)configuration).GetReloadToken();
            using var changeReg = changeToken.RegisterChangeCallback(_ =>
            {
                Logger.LogInformation("Configuration changed, restarting service");
                restartCts.Cancel();
            }, null);

            await RunAsync(restartCts.Token);

            if (!stoppingToken.IsCancellationRequested)
            {
                Logger.LogInformation("Restarting with updated configuration");
            }
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        var intervalMs = configuration.GetValue<int>("TempCheckIntervalMs");
        Logger.LogInformation($"Starting service on interval: {intervalMs}ms");

        var ip = configuration.GetValue<string>("CerboIP") ?? "192.168.1.100";
        Logger.LogInformation($"Using IP: {ip}");
        var tempThresholdF = configuration.GetValue<double>("TempThresholdDegF");
        Logger.LogInformation($"Using temp threshold: {tempThresholdF}F");
        var tempThresholdOffDefF = configuration.GetValue<double>("TempThresholdOffDegF");
        Logger.LogInformation($"Using temp threshold off: {tempThresholdOffDefF}F");
        if (tempThresholdOffDefF < tempThresholdF)
            Logger.LogWarning($"Temp threshold off ({tempThresholdOffDefF}F) is below temp threshold ({tempThresholdF}F); it is ignored and the relay switches at {tempThresholdF}F with no hysteresis");
        var sensorId = configuration.GetValue<byte>("SensorVRMInstance");
        Logger.LogInformation($"Using VRM sensor ID: {sensorId}");
        var relayControlPin = configuration.GetValue<int>("RelayGPIOPin");
        relayControl.InitializePin(relayControlPin);
        Logger.LogInformation($"Using relay control GPIO pin: {relayControlPin}");
        // Initial state is off, set before the LEDs so an LED failure can't leave the relay on. The status tracker may
        // still show the relay on from before a restart (e.g. after a power loss), and the temperature when it actually
        // went off isn't known.
        relayControl.TurnOff();
        statusTracker.RecordRelayOff(temperatureF: null);

        var heatOnLed = configuration.GetValue<int>("HeatOnLed");
        Logger.LogInformation($"Heat ON LED: {heatOnLed}");
        var systemRunningLed = configuration.GetValue<int>("SystemRunningLed");
        Logger.LogInformation($"System running LED: {systemRunningLed}");
        systemLed.InitializePin(systemRunningLed);
        heatLed.InitializePin(heatOnLed);
        heatLed.TurnOff();
        double? lastTemperature = null;

        using var watchdog = timeProvider.CreateTimer(_ =>
        {
            Logger.LogWarning("Watchdog triggered: loop has not updated in {Interval}ms", intervalMs * 2);
            systemLed.TurnOff();
        }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        while (!token.IsCancellationRequested)
        {
            try
            {
                var temperature = await temperatureSource.GetTemperatureF(ip, 502, sensorId, Logger, token);

                if (temperature.HasValue)
                {
                    lastTemperature = temperature;
                    statusTracker.UpdateTemperature(temperature.Value);
                }

                // Turn on relay if temperature is at or below the on threshold
                if (temperature <= tempThresholdF)
                {
                    var wasOn = relayControl.IsOn;
                    relayControl.TurnOn();
                    // Record right after switching, so an LED failure can't leave the status out of step with the relay
                    statusTracker.RecordRelayOn(temperature!.Value);
                    heatLed.TurnOn();
                    if (!wasOn)
                        Logger.LogInformation($"Relay turned on: {temperature} <= {tempThresholdF}");
                }
                // Turn off relay if temperature is above the off threshold. Only checked when the on
                // condition is false, so an off threshold set below the on threshold can't toggle the relay.
                else if (temperature > tempThresholdOffDefF)
                {
                    var wasOn = relayControl.IsOn;
                    relayControl.TurnOff();
                    statusTracker.RecordRelayOff(temperature!.Value);
                    heatLed.TurnOff();
                    if (wasOn)
                        Logger.LogInformation($"Relay turned off: {temperature} > {tempThresholdOffDefF}");
                }

                systemLed.TurnOn();
                watchdog.Change(TimeSpan.FromMilliseconds(intervalMs * 2), Timeout.InfiniteTimeSpan);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error in main loop");
                systemLed.TurnOff();
            }
            finally
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(intervalMs), timeProvider, token);
                }
                catch (OperationCanceledException) { }
            }
        }

        watchdog.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        relayControl.TurnOff();
        statusTracker.RecordRelayOff(lastTemperature);
        heatLed.TurnOff();
        systemLed.TurnOff();
    }
}
