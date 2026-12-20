using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Shore.Core.Settings;

namespace Shore.Engine.Settings;

/// <summary>Reads and writes the user's <c>settings.json</c>.</summary>
public sealed class SettingsStore(AppPaths paths, TimeProvider timeProvider, ILogger<SettingsStore> logger)
{
    public ShoreSettings Load()
    {
        string path = paths.SettingsFile;
        if (!File.Exists(path))
        {
            return new ShoreSettings();
        }

        try
        {
            using FileStream stream = File.OpenRead(path);
            return JsonSerializer.Deserialize(stream, SettingsJsonContext.Default.ShoreSettings) ?? new ShoreSettings();
        }
        catch (JsonException ex)
        {
            string backup = $"{path}.broken-{timeProvider.GetUtcNow():yyyyMMddHHmmss}";
            File.Move(path, backup);
            logger.LogWarning(ex, "settings.json is invalid and was moved to {Backup}. Using defaults.", backup);
            return new ShoreSettings();
        }
    }

    public void Save(ShoreSettings settings)
    {
        string path = paths.SettingsFile;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        using (FileStream stream = File.Create(temp))
        {
            JsonSerializer.Serialize(stream, settings, SettingsJsonContext.Default.ShoreSettings);
        }

        File.Move(temp, path, overwrite: true);
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(ShoreSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;
