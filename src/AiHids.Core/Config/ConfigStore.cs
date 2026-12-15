using System.Text.Json;

namespace AiHids.Core.Config;

public static class ConfigStore
{
    public static AiHidsConfig LoadOrCreateDefault(string configPath, out IReadOnlyList<string> validationErrors, bool createIfMissing = true)
    {
        if (!File.Exists(configPath))
        {
            var defaultConfig = new AiHidsConfig();
            if (createIfMissing)
            {
                Save(configPath, defaultConfig);
            }

            validationErrors = ConfigValidator.Validate(defaultConfig);
            return defaultConfig;
        }

        try
        {
            string json = File.ReadAllText(configPath);
            AiHidsConfig? loaded = JsonSerializer.Deserialize<AiHidsConfig>(json, AiHidsConstants.JsonOptions);
            if (loaded is null)
            {
                validationErrors = ["Configuration file deserialized to null."];
                return new AiHidsConfig();
            }

            validationErrors = ConfigValidator.Validate(loaded);
            return loaded;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            validationErrors = [$"Failed to read configuration '{configPath}': {ex.Message}"];
            return new AiHidsConfig();
        }
    }

    public static void Save(string configPath, AiHidsConfig config)
    {
        IReadOnlyList<string> errors = ConfigValidator.Validate(config);
        if (errors.Count > 0)
        {
            throw new InvalidOperationException($"Cannot save invalid configuration: {string.Join("; ", errors)}");
        }

        string? dir = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = $"{configPath}.{Guid.NewGuid():N}.tmp";
        string json = JsonSerializer.Serialize(config, AiHidsConstants.JsonOptions);
        File.WriteAllText(tempPath, json + Environment.NewLine, new System.Text.UTF8Encoding(false));
        File.Move(tempPath, configPath, overwrite: true);
    }
}
