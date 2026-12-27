using System.Text.Json;
using MyDb.Core.Models;
using MyDb.Core.Serialization;

namespace MyDb.Core.Config;

public sealed class ProfileStore
{
    private static readonly HashSet<string> ValidSslModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Disable", "Allow", "Prefer", "Require", "VerifyCA", "VerifyFull",
    };

    private readonly string _profilesPath;

    public ProfileStore(string? configDirectory = null)
    {
        _profilesPath = ConfigPaths.GetProfilesPath(configDirectory);
    }

    public string ProfilesPath => _profilesPath;

    public ProfileLoadResult Load()
    {
        if (!File.Exists(_profilesPath))
        {
            return new ProfileLoadResult(new ProfilesConfig(), [], []);
        }

        string json = File.ReadAllText(_profilesPath);
        return ParseAndValidate(json);
    }

    public static ProfileLoadResult ParseAndValidate(string json)
    {
        List<string> warnings = [];
        List<string> errors = [];

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        }
        catch (JsonException ex)
        {
            return new ProfileLoadResult(new ProfilesConfig(), warnings, [$"Invalid JSON in profiles.json: {ex.Message}"]);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new ProfileLoadResult(new ProfilesConfig(), warnings, ["profiles.json root must be a JSON object."]);
            }

            if (doc.RootElement.TryGetProperty("profiles", out JsonElement profilesEl) &&
                profilesEl.ValueKind == JsonValueKind.Array)
            {
                int index = 0;
                foreach (JsonElement item in profilesEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object)
                    {
                        string label = item.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String
                            ? nameEl.GetString() ?? $"#{index}"
                            : $"#{index}";

                        foreach (JsonProperty prop in item.EnumerateObject())
                        {
                            if (prop.Name.Equals("password", StringComparison.OrdinalIgnoreCase))
                            {
                                warnings.Add(
                                    $"Profile '{label}' contains a plaintext 'password' field which is rejected for security. " +
                                    "Use 'passwordEnv', PGPASSWORD, or ~/.pgpass instead.");
                            }
                        }
                    }

                    index++;
                }
            }
        }

        ProfilesConfig? config;
        try
        {
            config = JsonSerializer.Deserialize(json, MyDbJsonContext.Default.ProfilesConfig);
        }
        catch (JsonException ex)
        {
            return new ProfileLoadResult(new ProfilesConfig(), warnings, [$"Failed to deserialize profiles.json: {ex.Message}"]);
        }

        config ??= new ProfilesConfig();

        HashSet<string> seenNames = new(StringComparer.OrdinalIgnoreCase);
        List<ConnectionProfile> validProfiles = [];

        foreach (ConnectionProfile p in config.Profiles)
        {
            bool profileValid = true;
            if (string.IsNullOrWhiteSpace(p.Name))
            {
                errors.Add("A connection profile is missing a required 'name'.");
                profileValid = false;
            }
            else if (!seenNames.Add(p.Name))
            {
                errors.Add($"Duplicate profile name '{p.Name}'.");
                profileValid = false;
            }

            if (string.IsNullOrWhiteSpace(p.Database))
            {
                errors.Add($"Profile '{p.Name}' is missing a required 'database'.");
                profileValid = false;
            }

            if (p.Dialect == DatabaseDialect.Postgres)
            {
                if (string.IsNullOrWhiteSpace(p.Host))
                {
                    errors.Add($"Profile '{p.Name}' is missing a required 'host'.");
                    profileValid = false;
                }

                if (p.Port is <= 0 or > 65535)
                {
                    errors.Add($"Profile '{p.Name}' has invalid port {p.Port}. Must be 1–65535.");
                    profileValid = false;
                }

                if (string.IsNullOrWhiteSpace(p.Username))
                {
                    errors.Add($"Profile '{p.Name}' is missing a required 'username'.");
                    profileValid = false;
                }

                if (!string.IsNullOrWhiteSpace(p.SslMode) && !ValidSslModes.Contains(p.SslMode))
                {
                    errors.Add($"Profile '{p.Name}' has unknown sslMode '{p.SslMode}'. Valid: {string.Join(", ", ValidSslModes)}.");
                    profileValid = false;
                }
            }

            if (profileValid)
            {
                validProfiles.Add(p);
            }
        }

        if (!string.IsNullOrWhiteSpace(config.DefaultProfile) &&
            !validProfiles.Any(p => p.Name.Equals(config.DefaultProfile, StringComparison.OrdinalIgnoreCase)))
        {
            warnings.Add($"defaultProfile '{config.DefaultProfile}' does not match any loaded profile.");
        }

        ProfilesConfig cleaned = config with { Profiles = validProfiles };
        return new ProfileLoadResult(cleaned, warnings, errors);
    }

    public void Save(ProfilesConfig config)
    {
        string? dir = Path.GetDirectoryName(_profilesPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(config, MyDbJsonContext.Default.ProfilesConfig);
        File.WriteAllText(_profilesPath, json + Environment.NewLine);
    }

    public static ConnectionProfile? ResolveProfile(ProfilesConfig config, string? requestedName)
    {
        string? target = string.IsNullOrWhiteSpace(requestedName) ? config.DefaultProfile : requestedName;
        if (string.IsNullOrWhiteSpace(target))
        {
            return config.Profiles.Count == 1 ? config.Profiles[0] : null;
        }

        return config.Profiles.FirstOrDefault(p => p.Name.Equals(target, StringComparison.OrdinalIgnoreCase));
    }

    public static string? ResolvePassword(ConnectionProfile profile, string? passwordOverride = null, Func<string, string?>? getEnv = null)
    {
        if (!string.IsNullOrEmpty(passwordOverride))
        {
            return passwordOverride;
        }

        getEnv ??= Environment.GetEnvironmentVariable;

        if (!string.IsNullOrWhiteSpace(profile.PasswordEnv))
        {
            string? envValue = getEnv(profile.PasswordEnv);
            if (!string.IsNullOrEmpty(envValue))
            {
                return envValue;
            }
        }

        string? pgPassword = getEnv("PGPASSWORD");
        return string.IsNullOrEmpty(pgPassword) ? null : pgPassword;
    }
}
