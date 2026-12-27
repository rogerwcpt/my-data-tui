using System.Text.Json;
using MyDb.Core.Models;
using MyDb.Core.Serialization;

namespace MyDb.Core.Config;

public sealed class SettingsStore
{
    private readonly string _settingsPath;

    public SettingsStore(string? configDirectory = null)
    {
        _settingsPath = ConfigPaths.GetSettingsPath(configDirectory);
    }

    public string SettingsPath => _settingsPath;

    public AppSettings Load()
    {
        if (!File.Exists(_settingsPath))
        {
            return new AppSettings();
        }

        string json = File.ReadAllText(_settingsPath);
        AppSettings? loaded = JsonSerializer.Deserialize(json, MyDbJsonContext.Default.AppSettings);
        if (loaded is null)
        {
            return new AppSettings();
        }

        return loaded with
        {
            DefaultMaxRows = loaded.DefaultMaxRows > 0 ? loaded.DefaultMaxRows : QueryExecutionOptions.DefaultPageSize,
            CommandTimeoutSeconds = loaded.CommandTimeoutSeconds > 0 ? loaded.CommandTimeoutSeconds : 30,
            Theme = string.Equals(loaded.Theme, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark",
        };
    }

    public void Save(AppSettings settings)
    {
        string? dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(settings, MyDbJsonContext.Default.AppSettings);
        File.WriteAllText(_settingsPath, json + Environment.NewLine);
    }
}
