using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;

namespace TankController.Tests;

/// <summary>Runs <see cref="MqttService"/> against an in-process broker, observed by a client acting as a dashboard.</summary>
[TestClass]
public sealed class MqttServiceTests
{
    private const string Prefix = "test/tank-controller";
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    private readonly string directory = Directory.CreateTempSubdirectory("tank-mqtt-").FullName;
    private readonly StatusTracker status;
    private readonly FakeRelay relay = new();
    private readonly FakeLed heatLed = new();
    // Part way through a second, to show the override's times are published in whole seconds
    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 9, 21, 3, 10, 0, 750, TimeSpan.Zero));
    private readonly HeaterControl heaterControl;
    private int port;
    private string appSettingsPath = null!;
    private MqttServer server = null!;
    private IConfigurationRoot config = null!;
    private MqttService service = null!;
    private RecordingClient dashboard = null!;

    public MqttServiceTests()
    {
        status = new StatusTracker(timeProvider: time);
        heaterControl = new HeaterControl(relay, heatLed, status, time, NullLoggerFactory.Instance);
    }

    [TestInitialize]
    public async Task InitializeAsync()
    {
        await StartBrokerAsync();

        appSettingsPath = Path.Combine(directory, "appsettings.json");
        File.WriteAllText(appSettingsPath, $$"""
            {
              "CerboIP": "192.168.10.100",
              "TempThresholdDegF": 34, // on at or below
              "TempThresholdOffDegF": 34.5,
              "Mqtt": { "Host": "127.0.0.1", "Port": {{port}}, "TopicPrefix": "{{Prefix}}" }
            }
            """);
        config = new ConfigurationBuilder().AddJsonFile(appSettingsPath, optional: false, reloadOnChange: true).Build();
        service = new MqttService(config, NullLoggerFactory.Instance, status, new ConfigEditor(appSettingsPath), heaterControl);
        dashboard = await RecordingClient.ConnectAsync(port, "dashboard");
    }

    [TestCleanup]
    public async Task CleanupAsync()
    {
        // Null checks keep a failed initialization's own error visible
        if (service is not null)
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
        }
        dashboard?.Dispose();
        server?.Dispose();
        (config as IDisposable)?.Dispose();
        heaterControl.Dispose();
        status.Dispose();
        Directory.Delete(directory, recursive: true);
    }

    [TestMethod]
    public async Task PublishesAvailabilityThresholdsAndStatus_WhenConnected()
    {
        status.UpdateTemperature(21.5);
        status.RecordRelayOn(21.5);

        await StartServiceAsync();

        Assert.AreEqual("online", (await dashboard.WaitForAsync(Topic("availability"))).Payload);
        using var configJson = JsonDocument.Parse((await dashboard.WaitForAsync(Topic("config"))).Payload);
        Assert.AreEqual(34.0, configJson.RootElement.GetProperty("TempThresholdDegF").GetDouble());
        Assert.AreEqual(34.5, configJson.RootElement.GetProperty("TempThresholdOffDegF").GetDouble());
        using var statusJson = JsonDocument.Parse((await dashboard.WaitForAsync(Topic("status"))).Payload);
        Assert.AreEqual(21.5, statusJson.RootElement.GetProperty("currentTemperatureF").GetDouble());
        Assert.IsTrue(statusJson.RootElement.GetProperty("relayIsOn").GetBoolean());
        Assert.AreEqual(JsonValueKind.String, statusJson.RootElement.GetProperty("relayChangedAt").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, statusJson.RootElement.GetProperty("override").ValueKind);
        Assert.IsFalse(statusJson.RootElement.TryGetProperty("recentEvents", out _));
    }

    [TestMethod]
    public async Task PublishesStatus_WhenRelayChanges()
    {
        await StartServiceAsync();
        // Wait for the first status, so the next one can only come from the change
        await dashboard.WaitForAsync(Topic("status"), m => m.Payload.Contains("\"relayIsOn\":false"));

        status.RecordRelayOn(30);

        await dashboard.WaitForAsync(Topic("status"), m => m.Payload.Contains("\"relayIsOn\":true"));
    }

    [TestMethod]
    public async Task RetainsMessages_ForLateSubscribers()
    {
        await StartServiceAsync();
        await dashboard.WaitForAsync(Topic("config"));
        await dashboard.WaitForAsync(Topic("status"));

        using var late = await RecordingClient.ConnectAsync(port, "late");

        Assert.IsTrue((await late.WaitForAsync(Topic("availability"))).Retain);
        Assert.IsTrue((await late.WaitForAsync(Topic("config"))).Retain);
        Assert.IsTrue((await late.WaitForAsync(Topic("status"))).Retain);
    }

    [TestMethod]
    public async Task AppliesThresholdEdit_AndPublishesResultAndUpdatedThresholds()
    {
        await StartServiceAsync();
        await dashboard.WaitForAsync(Topic("availability"), m => m.Payload == "online");

        await dashboard.PublishAsync(Topic("config/set"), """{ "TempThresholdOffDegF": 36 }""");

        using var result = JsonDocument.Parse((await dashboard.WaitForAsync(Topic("config/set/result"))).Payload);
        Assert.IsTrue(result.RootElement.GetProperty("success").GetBoolean());
        Assert.AreEqual(36.0, result.RootElement.GetProperty("config").GetProperty("TempThresholdOffDegF").GetDouble());
        await dashboard.WaitForAsync(Topic("config"), m => m.Payload.Contains("\"TempThresholdOffDegF\":36"));
        Assert.AreEqual(new HeaterThresholds(34, 36), new ConfigEditor(appSettingsPath).ReadThresholds());
    }

    [TestMethod]
    public async Task RejectsInvalidEdit_WithoutChangingThresholds()
    {
        await StartServiceAsync();
        await dashboard.WaitForAsync(Topic("availability"), m => m.Payload == "online");

        await dashboard.PublishAsync(Topic("config/set"), """{ "TempThresholdOffDegF": 30 }""");

        using var result = JsonDocument.Parse((await dashboard.WaitForAsync(Topic("config/set/result"))).Payload);
        Assert.IsFalse(result.RootElement.GetProperty("success").GetBoolean());
        Assert.AreNotEqual(0, result.RootElement.GetProperty("errors").GetArrayLength());
        Assert.AreEqual(new HeaterThresholds(34, 34.5), new ConfigEditor(appSettingsPath).ReadThresholds());
    }

    [TestMethod]
    public async Task IgnoresRetainedEdits()
    {
        await dashboard.PublishAsync(Topic("config/set"), """{ "TempThresholdDegF": 30 }""", retain: true);

        await StartServiceAsync();

        using var result = JsonDocument.Parse((await dashboard.WaitForAsync(Topic("config/set/result"))).Payload);
        Assert.IsFalse(result.RootElement.GetProperty("success").GetBoolean());
        Assert.AreEqual(new HeaterThresholds(34, 34.5), new ConfigEditor(appSettingsPath).ReadThresholds());
    }

    [TestMethod]
    public async Task RepublishesThresholds_WhenAppSettingsChangesOnDisk()
    {
        await StartServiceAsync();
        await dashboard.WaitForAsync(Topic("config"));

        new ConfigEditor(appSettingsPath).Apply("""{ "TempThresholdDegF": 32 }""");

        await dashboard.WaitForAsync(Topic("config"), m => m.Payload.Contains("\"TempThresholdDegF\":32"));
    }

    [TestMethod]
    public async Task KeepsPublishingStatus_WhenThresholdsCantBeRead()
    {
        // A quoted number is fine for the app's configuration binder, but the editor can't replace it in place
        File.WriteAllText(appSettingsPath, File.ReadAllText(appSettingsPath).Replace("\"TempThresholdDegF\": 34,", "\"TempThresholdDegF\": \"34\","));
        status.UpdateTemperature(40);

        await StartServiceAsync();

        await dashboard.WaitForAsync(Topic("status"), m => m.Payload.Contains("\"currentTemperatureF\":40"));
        Assert.IsFalse(dashboard.Snapshot().Any(m => m.Topic == Topic("config")));
    }

    [TestMethod]
    public async Task PublishesFinalStatusThenOffline_AndDisconnectsCleanly_WhenStopped()
    {
        var serviceDisconnect = new TaskCompletionSource<MqttClientDisconnectType>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.ClientDisconnectedAsync += e =>
        {
            if (e.ClientId.StartsWith("tank-controller-", StringComparison.Ordinal))
                serviceDisconnect.TrySetResult(e.DisconnectType);
            return Task.CompletedTask;
        };
        await StartServiceAsync();
        await dashboard.WaitForAsync(Topic("status"));
        var statusesBeforeStop = dashboard.Snapshot().Count(m => m.Topic == Topic("status"));

        await service.StopAsync(CancellationToken.None);

        await dashboard.WaitForAsync(Topic("availability"), m => m.Payload == "offline");
        var messages = dashboard.Snapshot();
        Assert.IsGreaterThan(statusesBeforeStop, messages.Count(m => m.Topic == Topic("status")));
        Assert.IsLessThan(
            messages.FindLastIndex(m => m.Topic == Topic("availability") && m.Payload == "offline"),
            messages.FindLastIndex(m => m.Topic == Topic("status")));
        // The broker publishes the same "offline" last will on an unclean drop, so check the service disconnected itself
        Assert.AreEqual(MqttClientDisconnectType.Clean, await serviceDisconnect.Task.WaitAsync(WaitTimeout));
    }

    [TestMethod]
    public async Task Stops_WhenHostNotConfigured()
    {
        var noHost = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Mqtt:Host"] = "" })
            .Build();
        using var disabled = new MqttService(noHost, NullLoggerFactory.Instance, status, new ConfigEditor(appSettingsPath), heaterControl);

        await disabled.StartAsync(CancellationToken.None);

        await disabled.ExecuteTask!.WaitAsync(WaitTimeout);
        Assert.IsTrue(disabled.ExecuteTask.IsCompletedSuccessfully);
    }

    [TestMethod]
    public async Task OverrideOn_SwitchesTheRelay_AnswersWithTheRequestId_AndPublishesStatus()
    {
        heaterControl.Start(34, 34.5, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(10));
        await StartServiceAsync();
        await dashboard.WaitForAsync(Topic("availability"), m => m.Payload == "online");
        var settings = File.ReadAllText(appSettingsPath);
        var untouched = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(appSettingsPath, untouched);

        await dashboard.PublishAsync(Topic("override/set"), """{ "requestId": "panel-1", "mode": "on", "minutes": 240 }""");

        var message = await dashboard.WaitForAsync(Topic("override/set/result"));
        Assert.IsFalse(message.Retain);
        using var result = JsonDocument.Parse(message.Payload);
        Assert.AreEqual("panel-1", result.RootElement.GetProperty("requestId").GetString());
        Assert.IsTrue(result.RootElement.GetProperty("success").GetBoolean());
        Assert.AreEqual(0, result.RootElement.GetProperty("errors").GetArrayLength());
        var applied = result.RootElement.GetProperty("override");
        Assert.AreEqual("on", applied.GetProperty("mode").GetString());
        Assert.AreEqual("2026-09-21T03:10:00Z", applied.GetProperty("startedAt").GetString());
        Assert.AreEqual("2026-09-21T07:10:00Z", applied.GetProperty("endsAt").GetString());
        Assert.IsTrue(relay.IsOn);

        var status = await dashboard.WaitForAsync(Topic("status"), m => m.Payload.Contains("\"relayIsOn\":true"));
        using var statusJson = JsonDocument.Parse(status.Payload);
        var inStatus = statusJson.RootElement.GetProperty("override");
        Assert.AreEqual("on", inStatus.GetProperty("mode").GetString());
        Assert.AreEqual("2026-09-21T07:10:00Z", inStatus.GetProperty("endsAt").GetString());
        // Unlike a threshold edit, appsettings.json is left alone, so nothing reloads the configuration and restarts
        // the control loop
        Assert.AreEqual(untouched, File.GetLastWriteTimeUtc(appSettingsPath));
        Assert.AreEqual(settings, File.ReadAllText(appSettingsPath));
    }

    [TestMethod]
    public async Task Status_CarriesTheSourceAndTimeOfTheReadingInForce()
    {
        heaterControl.Start(34, 34.5, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(10));
        await StartServiceAsync();
        var readAt = time.GetUtcNow().UtcDateTime;

        heaterControl.ApplyReadings(40, null);

        using (var tanks = JsonDocument.Parse((await dashboard.WaitForAsync(Topic("status"), m => m.Payload.Contains("\"temperatureSource\":\"tanks\""))).Payload))
        {
            Assert.AreEqual(readAt, tanks.RootElement.GetProperty("temperatureReadAt").GetDateTime());
            Assert.AreEqual(40.0, tanks.RootElement.GetProperty("currentTemperatureF").GetDouble());
        }

        // The reading goes stale with nothing to replace it: the fake clock fires the heater control's timer here
        time.Advance(TimeSpan.FromSeconds(160));

        using (var neither = JsonDocument.Parse((await dashboard.WaitForAsync(Topic("status"),
            m => m.Payload.Contains("\"temperatureSource\":null") && m.Payload.Contains("\"relayIsOn\":true"))).Payload))
        {
            Assert.AreEqual(JsonValueKind.Null, neither.RootElement.GetProperty("temperatureReadAt").ValueKind);
            // The last value, as before; the source is what says it isn't current
            Assert.AreEqual(40.0, neither.RootElement.GetProperty("currentTemperatureF").GetDouble());
        }

        heaterControl.ApplyReadings(null, 30);

        using var outside = JsonDocument.Parse((await dashboard.WaitForAsync(Topic("status"), m => m.Payload.Contains("\"temperatureSource\":\"outside\""))).Payload);
        Assert.AreEqual(time.GetUtcNow().UtcDateTime, outside.RootElement.GetProperty("temperatureReadAt").GetDateTime());
        Assert.AreEqual(30.0, outside.RootElement.GetProperty("currentTemperatureF").GetDouble());
    }

    [TestMethod]
    public async Task OverrideThatCantSwitchTheRelay_IsRefused_AndChangesNothing()
    {
        heaterControl.Start(34, 34.5, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(10));
        heatLed.FailTurnOn = true;
        await StartServiceAsync();
        await dashboard.WaitForAsync(Topic("availability"), m => m.Payload == "online");

        await dashboard.PublishAsync(Topic("override/set"), """{ "requestId": "panel-4", "mode": "on", "minutes": 60 }""");

        using var result = JsonDocument.Parse((await dashboard.WaitForAsync(Topic("override/set/result"))).Payload);
        Assert.AreEqual("panel-4", result.RootElement.GetProperty("requestId").GetString());
        Assert.IsFalse(result.RootElement.GetProperty("success").GetBoolean());
        Assert.Contains("GPIO write failed", result.RootElement.GetProperty("errors")[0].GetString()!);
        Assert.AreEqual(JsonValueKind.Null, result.RootElement.GetProperty("override").ValueKind);
        Assert.IsNull(heaterControl.Current);
        Assert.IsFalse(relay.IsOn);
    }

    [TestMethod]
    public async Task OverrideOff_IsRefusedAtTheFreezeFloor_WithTheRequestId()
    {
        heaterControl.Start(34, 34.5, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(10));
        heaterControl.ApplyReadings(33, null);
        await StartServiceAsync();
        await dashboard.WaitForAsync(Topic("availability"), m => m.Payload == "online");

        await dashboard.PublishAsync(Topic("override/set"), """{ "requestId": "panel-2", "mode": "off", "minutes": 60 }""");

        using var result = JsonDocument.Parse((await dashboard.WaitForAsync(Topic("override/set/result"))).Payload);
        Assert.AreEqual("panel-2", result.RootElement.GetProperty("requestId").GetString());
        Assert.IsFalse(result.RootElement.GetProperty("success").GetBoolean());
        Assert.AreEqual(1, result.RootElement.GetProperty("errors").GetArrayLength());
        Assert.AreEqual(JsonValueKind.Null, result.RootElement.GetProperty("override").ValueKind);
        Assert.IsTrue(relay.IsOn);
    }

    [TestMethod]
    public async Task OverrideAuto_Succeeds_AndEndsTheOverride()
    {
        heaterControl.Start(34, 34.5, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(10));
        heaterControl.ApplyReadings(40, null);
        heaterControl.SetOverride(OverrideMode.On, 60);
        await StartServiceAsync();
        await dashboard.WaitForAsync(Topic("availability"), m => m.Payload == "online");

        await dashboard.PublishAsync(Topic("override/set"), """{ "requestId": "panel-3", "mode": "auto" }""");

        using var result = JsonDocument.Parse((await dashboard.WaitForAsync(Topic("override/set/result"))).Payload);
        Assert.AreEqual("panel-3", result.RootElement.GetProperty("requestId").GetString());
        Assert.IsTrue(result.RootElement.GetProperty("success").GetBoolean());
        Assert.AreEqual(JsonValueKind.Null, result.RootElement.GetProperty("override").ValueKind);
        Assert.IsFalse(relay.IsOn);
        await dashboard.WaitForAsync(Topic("status"), m => m.Payload.Contains("\"override\":null") && m.Payload.Contains("\"relayIsOn\":false"));
    }

    [TestMethod]
    [DataRow("240", true)]
    [DataRow("240.0", true)]
    [DataRow("2.4e2", true)]
    [DataRow("1.5", false)]
    [DataRow("\"240\"", false)]
    [DataRow("null", false)]
    [DataRow("true", false)]
    [DataRow("1e20", false)]
    public async Task OverrideMinutes_MustBeAWholeNumber(string minutes, bool accepted)
    {
        heaterControl.Start(34, 34.5, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(10));
        await StartServiceAsync();
        await dashboard.WaitForAsync(Topic("availability"), m => m.Payload == "online");

        await dashboard.PublishAsync(Topic("override/set"), $$"""{ "requestId": "r", "mode": "on", "minutes": {{minutes}} }""");

        using var result = JsonDocument.Parse((await dashboard.WaitForAsync(Topic("override/set/result"))).Payload);
        Assert.AreEqual("r", result.RootElement.GetProperty("requestId").GetString());
        Assert.AreEqual(accepted, result.RootElement.GetProperty("success").GetBoolean());
        Assert.AreEqual(accepted, relay.IsOn);
    }

    [TestMethod]
    [DataRow("not json")]
    [DataRow("[]")]
    [DataRow("42")]
    public async Task MalformedOverrideRequest_IsRefused(string request)
    {
        heaterControl.Start(34, 34.5, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(10));
        await StartServiceAsync();
        await dashboard.WaitForAsync(Topic("availability"), m => m.Payload == "online");

        await dashboard.PublishAsync(Topic("override/set"), request);

        using var result = JsonDocument.Parse((await dashboard.WaitForAsync(Topic("override/set/result"))).Payload);
        Assert.AreEqual(JsonValueKind.Null, result.RootElement.GetProperty("requestId").ValueKind);
        Assert.IsFalse(result.RootElement.GetProperty("success").GetBoolean());
        Assert.AreNotEqual(0, result.RootElement.GetProperty("errors").GetArrayLength());
        Assert.IsFalse(relay.IsOn);
    }

    [TestMethod]
    public async Task EmptyOverrideMessage_IsIgnored()
    {
        heaterControl.Start(34, 34.5, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(10));
        await StartServiceAsync();
        await dashboard.WaitForAsync(Topic("availability"), m => m.Payload == "online");

        // Messages from one client arrive in order, so a result for the empty message would come first
        await dashboard.PublishAsync(Topic("override/set"), "");
        await dashboard.PublishAsync(Topic("override/set"), """{ "requestId": "after-empty", "mode": "auto" }""");

        using var result = JsonDocument.Parse((await dashboard.WaitForAsync(Topic("override/set/result"))).Payload);
        Assert.AreEqual("after-empty", result.RootElement.GetProperty("requestId").GetString());
    }

    [TestMethod]
    public async Task RetainedOverrideRequest_IsRefusedAndCleared()
    {
        await dashboard.PublishAsync(Topic("override/set"), """{ "requestId": "stale", "mode": "on", "minutes": 240 }""", retain: true);
        heaterControl.Start(34, 34.5, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(10));

        await StartServiceAsync();

        using var result = JsonDocument.Parse((await dashboard.WaitForAsync(Topic("override/set/result"))).Payload);
        Assert.AreEqual("stale", result.RootElement.GetProperty("requestId").GetString());
        Assert.IsFalse(result.RootElement.GetProperty("success").GetBoolean());
        Assert.Contains("retain", result.RootElement.GetProperty("errors")[0].GetString()!);
        Assert.AreEqual(JsonValueKind.Null, result.RootElement.GetProperty("override").ValueKind);
        Assert.IsFalse(relay.IsOn);
        Assert.IsNull(heaterControl.Current);
        // Cleared from the broker, so it isn't refused again at every reconnect
        await dashboard.WaitForAsync(Topic("override/set"), m => m.Payload.Length == 0);
        await WaitUntilAsync(async () => !(await server.GetRetainedMessagesAsync()).Any(m => m.Topic == Topic("override/set")), "the stale request to be cleared");
    }

    private Task StartServiceAsync() => service.StartAsync(CancellationToken.None);

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string description)
    {
        using var timeout = new CancellationTokenSource(WaitTimeout);
        while (!await condition())
        {
            if (timeout.IsCancellationRequested)
                throw new TimeoutException($"Timed out waiting for {description}.");
            await Task.Delay(20);
        }
    }

    /// <summary>Starts the broker on a free loopback port, choosing again if another test takes the port first.</summary>
    private async Task StartBrokerAsync()
    {
        var serverFactory = new MqttServerFactory();
        for (var attempt = 1; ; attempt++)
        {
            port = GetFreePort();
            server = serverFactory.CreateMqttServer(serverFactory.CreateServerOptionsBuilder()
                .WithDefaultEndpoint()
                .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback)
                .WithDefaultEndpointBoundIPV6Address(IPAddress.IPv6Loopback)
                .WithDefaultEndpointPort(port)
                .Build());
            try
            {
                await server.StartAsync();
                return;
            }
            catch (Exception ex) when (attempt < 5 && (ex is SocketException || ex.InnerException is SocketException))
            {
                server.Dispose();
            }
        }
    }

    private static string Topic(string name) => $"{Prefix}/{name}";

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed record Received(string Topic, string Payload, bool Retain);

    /// <summary>MQTT client subscribed to every test topic that keeps what it receives, in arrival order.</summary>
    private sealed class RecordingClient : IDisposable
    {
        private readonly IMqttClient client = new MqttClientFactory().CreateMqttClient();
        private readonly List<Received> messages = [];
        private readonly SemaphoreSlim arrived = new(0);

        public static async Task<RecordingClient> ConnectAsync(int port, string clientId)
        {
            var recorder = new RecordingClient();
            recorder.client.ApplicationMessageReceivedAsync += e =>
            {
                // Copy the payload now; the buffer isn't guaranteed to outlive the handler. MQTTnet gives null for an empty payload.
                var message = new Received(e.ApplicationMessage.Topic, e.ApplicationMessage.ConvertPayloadToString() ?? "", e.ApplicationMessage.Retain);
                lock (recorder.messages)
                {
                    recorder.messages.Add(message);
                }
                recorder.arrived.Release();
                return Task.CompletedTask;
            };

            var options = new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithClientId(clientId).Build();
            await recorder.client.ConnectAsync(options, CancellationToken.None);
            await recorder.client.SubscribeAsync($"{Prefix}/#", MqttQualityOfServiceLevel.AtLeastOnce, CancellationToken.None);
            return recorder;
        }

        public Task PublishAsync(string topic, string payload, bool retain = false) =>
            client.PublishStringAsync(topic, payload, MqttQualityOfServiceLevel.AtLeastOnce, retain, CancellationToken.None);

        public List<Received> Snapshot()
        {
            lock (messages)
            {
                return [.. messages];
            }
        }

        public async Task<Received> WaitForAsync(string topic, Func<Received, bool>? matches = null)
        {
            using var timeout = new CancellationTokenSource(WaitTimeout);
            while (true)
            {
                lock (messages)
                {
                    var found = messages.FirstOrDefault(m => m.Topic == topic && (matches == null || matches(m)));
                    if (found != null)
                        return found;
                }

                await arrived.WaitAsync(timeout.Token);
            }
        }

        public void Dispose()
        {
            client.Dispose();
            arrived.Dispose();
        }
    }
}
