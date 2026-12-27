namespace MyDb.Core.Config;

public static class ConfigPaths
{
    public const string ConfigDirEnvVar = "MYDB_CONFIG_DIR";

    public static string GetConfigDirectory()
    {
        string? overrideDir = Environment.GetEnvironmentVariable(ConfigDirEnvVar);
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            return overrideDir;
        }

        if (OperatingSystem.IsWindows())
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "mydb");
        }

        string? xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (!string.IsNullOrWhiteSpace(xdgConfig))
        {
            return Path.Combine(xdgConfig, "mydb");
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".config", "mydb");
    }

    public static string GetProfilesPath(string? configDirectory = null)
        => Path.Combine(configDirectory ?? GetConfigDirectory(), "profiles.json");

    public static string GetSettingsPath(string? configDirectory = null)
        => Path.Combine(configDirectory ?? GetConfigDirectory(), "settings.json");

    public static string GetHistoryPath(string? configDirectory = null)
        => Path.Combine(configDirectory ?? GetConfigDirectory(), "history.jsonl");

    public static string GetWorkspacePath(string? configDirectory = null)
        => Path.Combine(configDirectory ?? GetConfigDirectory(), "workspace.json");

    public static string GetQueriesDirectory(string? configDirectory = null)
        => Path.Combine(configDirectory ?? GetConfigDirectory(), "queries");
}
