using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace TankController;

internal class Service : BackgroundService
{
    // The "Outside" RuuviTag on the Cerbo
    private const byte DefaultFallbackSensor = 34;

    private readonly IConfiguration configuration;
    private readonly IRelayControl relayControl;
    private readonly ITemperature temperatureSource;
    private readonly ILedControl systemLed;
    private readonly ILedControl heatLed;
    private readonly StatusTracker statusTracker;
    private readonly HeaterControl heaterControl;
    private readonly TimeProvider timeProvider;

    private ILogger Logger { get; }

    public Service(IConfiguration configuration, ILoggerFactory loggerFactory, IRelayControl relayControl, ITemperature temperatureSource,
        StatusTracker statusTracker, HeaterControl heaterControl, TimeProvider timeProvider,
        [FromKeyedServices("SystemLed")] ILedControl systemLed,
        [FromKeyedServices("HeatLed")] ILedControl heatLed)
    {
        this.configuration = configuration;
        this.relayControl = relayControl;
        this.temperatureSource = temperatureSource;
        this.statusTracker = statusTracker;
        this.heaterControl = heaterControl;
        this.timeProvider = timeProvider;
        this.systemLed = systemLed;
        this.heatLed = heatLed;
        Logger = loggerFactory.CreateLogger(GetType().Name);
    }


    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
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
        finally
        {
            // An override doesn't outlive the service, even one that fails, so the final status shows the thresholds in
            // charge and no late request can switch the relay
            heaterControl.Shutdown();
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
        var fallbackSensorId = configuration.GetValue("FallbackSensorVRMInstance", DefaultFallbackSensor);
        Logger.LogInformation($"Using VRM fallback sensor ID: {fallbackSensorId}");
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

        using var watchdog = timeProvider.CreateTimer(_ =>
        {
            Logger.LogWarning("Watchdog triggered: loop has not updated in {Interval}ms", intervalMs * 2);
            systemLed.TurnOff();
        }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        // The relay is ready, so from here an override switches it directly rather than waiting for a reading
        heaterControl.Start(tempThresholdF, tempThresholdOffDefF, TimeSpan.FromMilliseconds(intervalMs), temperatureSource.ReadTimeout);

        while (!token.IsCancellationRequested)
        {
            try
            {
                double? tanksF = null;
                Exception? tanksError = null;
                try
                {
                    tanksF = await temperatureSource.GetTemperatureF(ip, 502, sensorId, Logger, token);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    // Reported once the fallback has had its chance
                    tanksError = ex;
                }

                // The fallback is read in every round the Tanks sensor gives nothing, not only once its reading is stale,
                // so it's already current if that happens
                double? outsideF = null;
                if (tanksF is null)
                {
                    try
                    {
                        outsideF = await temperatureSource.GetTemperatureF(ip, 502, fallbackSensorId, Logger, token);
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        Logger.LogWarning(ex, "Failed to read the fallback sensor");
                    }
                }

                // Every round is reported, failed ones too: acts on the Tanks reading, else the fallback, else turns the
                // heat on, unless an override is holding the relay on or off
                heaterControl.ApplyReadings(tanksF, outsideF);

                if (tanksError is not null)
                {
                    // Still an error in the main loop, as before: the fallback keeps the heat right, not the sensor
                    Logger.LogError(tanksError, "Error in main loop");
                    systemLed.TurnOff();
                }
                else
                {
                    systemLed.TurnOn();
                    watchdog.Change(TimeSpan.FromMilliseconds(intervalMs * 2), Timeout.InfiniteTimeSpan);
                }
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
        // Switches the relay and heat LED off, and stops overrides switching them until the loop starts again
        heaterControl.Stop();
        systemLed.TurnOff();
    }
}
