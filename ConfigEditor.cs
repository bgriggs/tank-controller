using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace TankController;

/// <summary>
/// The heater's on and off temperatures. They serialize with the appsettings.json names, so a published copy can be
/// edited and sent back as a threshold edit.
/// </summary>
internal sealed record HeaterThresholds(
    [property: JsonPropertyName(ConfigEditor.OnThreshold)] double TempThresholdDegF,
    [property: JsonPropertyName(ConfigEditor.OffThreshold)] double TempThresholdOffDegF);

/// <summary>
/// Outcome of a threshold edit. <see cref="Thresholds"/> holds the values after a successful edit, or the unchanged
/// values when it fails.
/// </summary>
internal sealed record ConfigEditResult(bool Success, IReadOnlyList<string> Errors, HeaterThresholds Thresholds);

/// <summary>
/// Reads and edits the heater thresholds in appsettings.json. An edit is a partial JSON object using the setting names,
/// e.g. <c>{ "TempThresholdOffDegF": 35 }</c>. It's validated as a whole, and only the edited numbers are replaced in
/// the file text, so comments and formatting survive. The file is written atomically, so an invalid edit changes
/// nothing and the configuration reload never sees a partial file.
/// </summary>
internal sealed class ConfigEditor(string appSettingsPath)
{
    public const string OnThreshold = "TempThresholdDegF";
    public const string OffThreshold = "TempThresholdOffDegF";

    private const double MinDegF = -40;
    private const double MaxDegF = 120;

    private static readonly string[] Settings = [OnThreshold, OffThreshold];
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    private static readonly JsonReaderOptions ReaderOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly object sync = new();

    public HeaterThresholds ReadThresholds()
    {
        lock (sync)
        {
            return ToThresholds(FindSettings(File.ReadAllBytes(appSettingsPath)));
        }
    }

    public ConfigEditResult Apply(string editJson)
    {
        lock (sync)
        {
            var file = File.ReadAllBytes(appSettingsPath);
            var locations = FindSettings(file);
            var current = ToThresholds(locations);

            JsonObject edit;
            try
            {
                if (JsonNode.Parse(editJson, documentOptions: DocumentOptions) is not JsonObject editObject || editObject.Count == 0)
                    return Rejected(current, "Edit must be a JSON object with at least one setting");
                edit = editObject;
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                return Rejected(current, $"Edit is not valid JSON: {ex.Message}");
            }

            var values = new Dictionary<string, double>
            {
                [OnThreshold] = current.TempThresholdDegF,
                [OffThreshold] = current.TempThresholdOffDegF,
            };
            var errors = new List<string>();
            foreach (var (name, value) in edit)
            {
                var setting = Array.Find(Settings, s => s.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (setting is null)
                    errors.Add($"Unknown setting '{name}'; only {OnThreshold} and {OffThreshold} can be edited");
                else if (value is JsonValue number && number.GetValueKind() == JsonValueKind.Number
                    && number.TryGetValue(out double degF) && degF is >= MinDegF and <= MaxDegF)
                    values[setting] = degF;
                else
                    errors.Add($"{setting} must be a number from {MinDegF} to {MaxDegF}");
            }

            if (errors.Count == 0 && values[OffThreshold] < values[OnThreshold])
                errors.Add($"{OffThreshold} ({values[OffThreshold]}) must not be below {OnThreshold} ({values[OnThreshold]})");

            if (errors.Count > 0)
                return new ConfigEditResult(false, errors, current);

            var updated = new HeaterThresholds(values[OnThreshold], values[OffThreshold]);
            // Skip unchanged edits: rewriting the file reloads configuration, which restarts the control loop.
            if (updated != current)
                Write(file, locations, values);
            return new ConfigEditResult(true, [], updated);
        }
    }

    private static HeaterThresholds ToThresholds(Dictionary<string, SettingLocation> locations) =>
        new(locations[OnThreshold].Value, locations[OffThreshold].Value);

    private static ConfigEditResult Rejected(HeaterThresholds current, string error) => new(false, [error], current);

    /// <summary>Finds each threshold's number in the top-level object, as byte offsets into the file.</summary>
    private Dictionary<string, SettingLocation> FindSettings(byte[] file)
    {
        var offset = file.AsSpan().StartsWith(Utf8Bom) ? Utf8Bom.Length : 0;
        var reader = new Utf8JsonReader(file.AsSpan(offset), ReaderOptions);
        var found = new Dictionary<string, SettingLocation>();
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1)
                continue;

            string? setting = null;
            foreach (var name in Settings)
            {
                if (reader.ValueTextEquals(name))
                    setting = name;
            }

            reader.Read();
            if (setting is not null && reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out var value))
                found[setting] = new SettingLocation(offset + (int)reader.TokenStartIndex, reader.ValueSpan.Length, value);
        }

        foreach (var name in Settings)
        {
            if (!found.ContainsKey(name))
                throw new InvalidOperationException($"{appSettingsPath} has no top-level numeric {name} setting");
        }

        return found;
    }

    private void Write(byte[] file, Dictionary<string, SettingLocation> locations, Dictionary<string, double> values)
    {
        using var output = new MemoryStream(file.Length + 16);
        var position = 0;
        foreach (var (name, location) in locations.OrderBy(l => l.Value.Start))
        {
            // Leave numbers that aren't changing exactly as written
            if (values[name] == location.Value)
                continue;

            output.Write(file, position, location.Start - position);
            output.Write(Encoding.UTF8.GetBytes(values[name].ToString(CultureInfo.InvariantCulture)));
            position = location.Start + location.Length;
        }
        output.Write(file, position, file.Length - position);

        var tempPath = appSettingsPath + ".tmp";
        using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write))
        {
            stream.Write(output.GetBuffer(), 0, (int)output.Length);
            // Flush to disk before the rename, so a power loss can't leave an empty appsettings.json that stops the app starting
            stream.Flush(flushToDisk: true);
        }
        // Rename is atomic, so the configuration reload never reads a partial file
        File.Move(tempPath, appSettingsPath, overwrite: true);
    }

    private readonly record struct SettingLocation(int Start, int Length, double Value);
}
