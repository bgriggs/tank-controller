using System.Text;
using Microsoft.Extensions.Configuration;

namespace TankController.Tests;

[TestClass]
public sealed class ConfigEditorTests
{
    // The non-ASCII comment before the thresholds checks that edits use byte offsets, not character offsets.
    private const string AppSettings = """
        {
          "CerboIP": "192.168.10.100",
          "SensorVRMInstance": 31, // VRM instance – see the Cerbo's sensor device page, °F
          "TempThresholdDegF": 34,
          "TempThresholdOffDegF": 34.5,
          "RelayGPIOPin": 26, // GPIO26 is pin 37 on RPi
          "NLog": {
            "rules": [ { "logger": "*", "minLevel": "Trace", "writeTo": "console" } ]
          }
        }
        """;

    private readonly string directory = Directory.CreateTempSubdirectory("tank-config-").FullName;

    private string AppSettingsPath => Path.Combine(directory, "appsettings.json");

    [TestInitialize]
    public void Setup() => File.WriteAllText(AppSettingsPath, AppSettings);

    [TestCleanup]
    public void Cleanup() => Directory.Delete(directory, recursive: true);

    private ConfigEditor CreateEditor() => new(AppSettingsPath);

    [TestMethod]
    public void ReadThresholds_ReturnsCurrentValues()
    {
        Assert.AreEqual(new HeaterThresholds(34, 34.5), CreateEditor().ReadThresholds());
    }

    [TestMethod]
    public void Apply_ReplacesOnlyEditedValue_KeepingCommentsAndFormatting()
    {
        var result = CreateEditor().Apply("""{ "TempThresholdOffDegF": 36 }""");

        Assert.IsTrue(result.Success);
        Assert.IsEmpty(result.Errors);
        Assert.AreEqual(new HeaterThresholds(34, 36), result.Thresholds);
        Assert.AreEqual(AppSettings.Replace("\"TempThresholdOffDegF\": 34.5", "\"TempThresholdOffDegF\": 36"), File.ReadAllText(AppSettingsPath));
        Assert.IsFalse(File.Exists(AppSettingsPath + ".tmp"));
    }

    [TestMethod]
    public void Apply_WritesValuesTheAppCanLoad()
    {
        var result = CreateEditor().Apply("""{ "TempThresholdDegF": 30.25, "TempThresholdOffDegF": 32 }""");

        Assert.IsTrue(result.Success);
        var config = new ConfigurationBuilder().AddJsonFile(AppSettingsPath).Build();
        Assert.AreEqual(30.25, config.GetValue<double>("TempThresholdDegF"));
        Assert.AreEqual(32.0, config.GetValue<double>("TempThresholdOffDegF"));
        Assert.AreEqual("192.168.10.100", config["CerboIP"]);
        Assert.AreEqual("console", config["NLog:rules:0:writeTo"]);
    }

    [TestMethod]
    public void Apply_MatchesNamesCaseInsensitively()
    {
        var result = CreateEditor().Apply("""{ "tempthresholddegf": 33 }""");

        Assert.IsTrue(result.Success);
        Assert.AreEqual(new HeaterThresholds(33, 34.5), CreateEditor().ReadThresholds());
    }

    [TestMethod]
    public void Apply_WithUnchangedValues_DoesNotRewriteFile()
    {
        var untouched = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(AppSettingsPath, untouched);

        var result = CreateEditor().Apply("""{ "TempThresholdDegF": 34 }""");

        Assert.IsTrue(result.Success);
        Assert.AreEqual(untouched, File.GetLastWriteTimeUtc(AppSettingsPath));
    }

    [TestMethod]
    public void Apply_IgnoresNestedSettings_AndHandlesNegativeAndExponentNumbers()
    {
        const string settings = """
            {
              "TempThresholdDegF": -1.5E1,
              "TempThresholdOffDegF": 2e1,
              "Nested": { "TempThresholdDegF": 99, "TempThresholdOffDegF": 100 }
            }
            """;
        File.WriteAllText(AppSettingsPath, settings);

        var result = CreateEditor().Apply("""{ "TempThresholdOffDegF": 25 }""");

        Assert.IsTrue(result.Success);
        Assert.AreEqual(new HeaterThresholds(-15, 25), result.Thresholds);
        Assert.AreEqual(settings.Replace("2e1", "25"), File.ReadAllText(AppSettingsPath));
    }

    [TestMethod]
    public void Apply_PreservesByteOrderMark()
    {
        File.WriteAllText(AppSettingsPath, AppSettings, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var result = CreateEditor().Apply("""{ "TempThresholdDegF": 33 }""");

        Assert.IsTrue(result.Success);
        CollectionAssert.AreEqual(new byte[] { 0xEF, 0xBB, 0xBF }, File.ReadAllBytes(AppSettingsPath)[..3]);
        Assert.AreEqual(new HeaterThresholds(33, 34.5), CreateEditor().ReadThresholds());
    }

    [TestMethod]
    [DataRow("""{ "TempThresholdOffDegF": 33.9 }""")]
    [DataRow("""{ "TempThresholdDegF": 40 }""")]
    [DataRow("""{ "TempThresholdDegF": 30, "TempThresholdOffDegF": 121 }""")]
    [DataRow("""{ "TempThresholdDegF": -41 }""")]
    [DataRow("""{ "TempThresholdDegF": "34" }""")]
    [DataRow("""{ "TempThresholdDegF": null }""")]
    [DataRow("""{ "CerboIP": "10.0.0.1" }""")]
    [DataRow("""{ "TempThresholdDegF": 33, "Unknown": 1 }""")]
    [DataRow("""{}""")]
    [DataRow("""[]""")]
    [DataRow("not json")]
    [DataRow("")]
    public void Apply_RejectsWholeEdit_WhenAnythingIsInvalid(string edit)
    {
        var result = CreateEditor().Apply(edit);

        Assert.IsFalse(result.Success);
        Assert.IsNotEmpty(result.Errors);
        Assert.AreEqual(new HeaterThresholds(34, 34.5), result.Thresholds);
        Assert.AreEqual(AppSettings, File.ReadAllText(AppSettingsPath));
    }

    [TestMethod]
    public void ReadThresholds_FileWithoutThreshold_Throws()
    {
        File.WriteAllText(AppSettingsPath, """{ "TempThresholdDegF": 34 }""");

        Assert.ThrowsExactly<InvalidOperationException>(() => CreateEditor().ReadThresholds());
    }
}
