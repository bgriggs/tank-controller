using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using MQTTnet;
using MQTTnet.Protocol;

namespace TankController;

/// <summary>Broker settings from the Mqtt section of appsettings.json. Changes take effect after a restart.</summary>
internal sealed class MqttSettings
{
    public string? Host { get; set; }
    public int Port { get; set; } = 1883;
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string TopicPrefix { get; set; } = "rv/tank-controller";
}

/// <summary>Topic names under the configured prefix.</summary>
internal sealed class MqttTopics(string prefix)
{
    private readonly string root = prefix.TrimEnd('/');

    public string Availability => $"{root}/availability";
    public string Status => $"{root}/status";
    public string Config => $"{root}/config";
    public string ConfigSet => $"{root}/config/set";
    public string ConfigSetResult => $"{root}/config/set/result";
}

/// <summary>Heater status published to the status topic. Times are UTC.</summary>
internal sealed record MqttStatus(
    DateTime AsOf,
    double? CurrentTemperatureF,
    bool RelayIsOn,
    DateTime? RelayChangedAt,
    double MonthlyOnHours,
    double MonthlyOnPercent);

/// <summary>Outcome of a threshold edit, published to the config/set/result topic.</summary>
internal sealed record MqttEditResult(bool Success, IReadOnlyList<string> Errors, HeaterThresholds? Config);

/// <summary>
/// Publishes heater status and thresholds to MQTT, and applies threshold edits received on config/set.
/// MQTT problems are logged and retried; they never affect heater control.
/// </summary>
internal sealed class MqttService : BackgroundService
{
    private const string Online = "online";
    private const string Offline = "offline";
    private const string RetainedEditError = "Retained edits are ignored; publish to config/set without the retain flag";

    private static readonly TimeSpan RepublishInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReconnectInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(10);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly StatusTracker status;
    private readonly ConfigEditor configEditor;

    // Wakes the publish loop when status or thresholds change; one pending wake-up covers any number of changes
    private readonly Channel<bool> wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private int configChanged = 1;

    private IConfiguration Config { get; }
    private ILogger Logger { get; }

    public MqttService(IConfiguration config, ILoggerFactory loggerFactory, StatusTracker status, ConfigEditor configEditor)
    {
        Config = config;
        Logger = loggerFactory.CreateLogger(GetType().Name);
        this.status = status;
        this.configEditor = configEditor;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RunAsync(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            // A faulted hosted service stops the whole app, which would also stop heater control
            Logger.LogError(ex, "MQTT stopped after an unexpected error; heater control continues");
        }
    }

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        var settings = Config.GetSection("Mqtt").Get<MqttSettings>() ?? new MqttSettings();
        if (string.IsNullOrWhiteSpace(settings.Host))
        {
            Logger.LogInformation("MQTT disabled: Mqtt:Host is not set");
            return;
        }

        var topics = new MqttTopics(settings.TopicPrefix);
        var options = BuildOptions(settings, topics);
        using var client = new MqttClientFactory().CreateMqttClient();
        client.ApplicationMessageReceivedAsync += e => OnMessageReceivedAsync(client, topics, e);
        // Thresholds edited by hand in appsettings.json are republished too
        using var configReload = ChangeToken.OnChange(Config.GetReloadToken, OnConfigChanged);
        status.Changed += Wake;
        try
        {
            var failing = false;
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    // Broker operations get their own timeout rather than the stopping token: canceling a pending MQTTnet
                    // publish can drop the connection, which would lose the final status and "offline" sent on stop
                    using var operationTimeout = new CancellationTokenSource(OperationTimeout);
                    if (!client.IsConnected)
                    {
                        await client.ConnectAsync(options, stoppingToken);
                        await client.SubscribeAsync(topics.ConfigSet, MqttQualityOfServiceLevel.AtLeastOnce, operationTimeout.Token);
                        await PublishRetainedAsync(client, topics.Availability, Online, operationTimeout.Token);
                        Interlocked.Exchange(ref configChanged, 1);
                        Logger.LogInformation("Connected to MQTT broker {Host}:{Port}", settings.Host, settings.Port);
                        failing = false;
                    }

                    if (Interlocked.Exchange(ref configChanged, 0) == 1 && ReadThresholds() is { } thresholds)
                    {
                        try
                        {
                            await PublishRetainedAsync(client, topics.Config, JsonSerializer.Serialize(thresholds), operationTimeout.Token);
                        }
                        catch
                        {
                            Interlocked.Exchange(ref configChanged, 1);
                            throw;
                        }
                    }

                    await PublishStatusAsync(client, topics, operationTimeout.Token);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    if (!failing)
                    {
                        Logger.LogWarning(ex, "MQTT broker {Host}:{Port} unavailable, retrying every {Seconds}s", settings.Host, settings.Port, ReconnectInterval.TotalSeconds);
                        failing = true;
                    }

                    // Start over with a fresh connection and subscription
                    await client.TryDisconnectAsync();
                }

                await WaitForWakeAsync(client.IsConnected ? RepublishInterval : ReconnectInterval, stoppingToken);
            }
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping; MQTTnet doesn't always report an interrupted connect as OperationCanceledException
        }
        finally
        {
            status.Changed -= Wake;
            await PublishOfflineAsync(client, topics);
        }
    }

    /// <summary>
    /// Reads the thresholds to publish, or returns null when appsettings.json can't be edited as it stands. That isn't a
    /// broker problem, so status keeps publishing; the thresholds are read again after the next configuration reload.
    /// </summary>
    private HeaterThresholds? ReadThresholds()
    {
        try
        {
            return configEditor.ReadThresholds();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Can't read thresholds from appsettings.json; not publishing them");
            return null;
        }
    }

    private async Task OnMessageReceivedAsync(IMqttClient client, MqttTopics topics, MqttApplicationMessageReceivedEventArgs e)
    {
        if (e.ApplicationMessage.Topic != topics.ConfigSet)
            return;

        var edit = e.ApplicationMessage.ConvertPayloadToString();
        MqttEditResult result;
        try
        {
            // A retained edit would be re-applied on every reconnect, undoing later changes
            if (e.ApplicationMessage.Retain)
            {
                result = new MqttEditResult(false, [RetainedEditError], configEditor.ReadThresholds());
            }
            else
            {
                var applied = configEditor.Apply(edit);
                result = new MqttEditResult(applied.Success, applied.Errors, applied.Thresholds);
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to apply threshold edit from MQTT");
            result = new MqttEditResult(false, [$"Failed to apply edit: {ex.Message}"], null);
        }

        if (result.Success)
        {
            Logger.LogInformation("Thresholds edited over MQTT: {Edit}", edit);
            OnConfigChanged();
        }
        else
        {
            Logger.LogWarning("Rejected threshold edit over MQTT: {Errors}", string.Join("; ", result.Errors));
        }

        try
        {
            // QoS 0 because waiting for an acknowledgement here would block the client's receive loop
            await client.PublishStringAsync(topics.ConfigSetResult, JsonSerializer.Serialize(result, JsonOptions), MqttQualityOfServiceLevel.AtMostOnce, retain: false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to publish threshold edit result");
        }
    }

    private Task PublishStatusAsync(IMqttClient client, MqttTopics topics, CancellationToken cancellationToken)
    {
        var snapshot = status.GetSnapshot();
        var payload = new MqttStatus(
            snapshot.AsOf,
            snapshot.CurrentTemperatureF,
            snapshot.RelayIsOn,
            snapshot.RecentEvents.Count > 0 ? snapshot.RecentEvents[0].Timestamp : null,
            snapshot.MonthlyOnHours,
            snapshot.MonthlyOnPercent);
        return PublishRetainedAsync(client, topics.Status, JsonSerializer.Serialize(payload, JsonOptions), cancellationToken);
    }

    private void OnConfigChanged()
    {
        Interlocked.Exchange(ref configChanged, 1);
        Wake();
    }

    private void Wake() => wake.Writer.TryWrite(true);

    private async Task WaitForWakeAsync(TimeSpan timeout, CancellationToken stoppingToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await wake.Reader.ReadAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            // Timed out; publish again anyway
        }
    }

    /// <summary>
    /// Publishes the final status, then marks the service offline. Heater control stops first (see Program), so the
    /// status shows the relay switched off. A clean disconnect doesn't send the will message, so "offline" is sent here.
    /// </summary>
    private async Task PublishOfflineAsync(IMqttClient client, MqttTopics topics)
    {
        if (!client.IsConnected)
            return;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await PublishStatusAsync(client, topics, timeout.Token);
            await PublishRetainedAsync(client, topics.Availability, Offline, timeout.Token);
            await client.DisconnectAsync(cancellationToken: timeout.Token);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to disconnect from MQTT broker cleanly");
        }
    }

    private static Task PublishRetainedAsync(IMqttClient client, string topic, string payload, CancellationToken cancellationToken) =>
        client.PublishStringAsync(topic, payload, MqttQualityOfServiceLevel.AtLeastOnce, retain: true, cancellationToken);

    private static MqttClientOptions BuildOptions(MqttSettings settings, MqttTopics topics)
    {
        var builder = new MqttClientOptionsBuilder()
            .WithTcpServer(settings.Host, settings.Port)
            .WithClientId($"tank-controller-{Environment.MachineName}")
            .WithCleanSession()
            .WithWillTopic(topics.Availability)
            .WithWillPayload(Offline)
            .WithWillRetain()
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);

        if (!string.IsNullOrEmpty(settings.Username))
            builder.WithCredentials(settings.Username, settings.Password);

        return builder.Build();
    }
}
