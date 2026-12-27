using System.Text.Json.Serialization;

namespace MyDb.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter<DatabaseDialect>))]
public enum DatabaseDialect
{
    Postgres,
    Sqlite,
}

public sealed record ConnectionProfile
{
    public required string Name { get; init; }
    public DatabaseDialect Dialect { get; init; } = DatabaseDialect.Postgres;
    public string Host { get; init; } = string.Empty;
    public int Port { get; set; } = 5432;
    public required string Database { get; init; }
    public string Username { get; init; } = string.Empty;
    public string? SslMode { get; set; }
    public string? PasswordEnv { get; set; }
    public string? Passfile { get; set; }
    public bool ReadOnly { get; set; }
    public string? BadgeColor { get; set; }
    public bool DisablePooling { get; set; }
    public bool NoResetOnClose { get; set; }
}

public sealed record ProfilesConfig
{
    public string? DefaultProfile { get; set; }
    public IReadOnlyList<ConnectionProfile> Profiles { get; set; } = [];
}

public sealed record ProfileLoadResult(
    ProfilesConfig Config,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Errors)
{
    public bool IsValid => Errors.Count == 0;
}

public sealed record AppSettings
{
    public int DefaultMaxRows { get; set; } = QueryExecutionOptions.DefaultPageSize;
    public int CommandTimeoutSeconds { get; set; } = 30;
    public string Theme { get; set; } = "dark";
    public bool AutoTriggerCompletion { get; set; } = true;
    public bool InspectorVisible { get; set; }
    public bool EnableLanguageServer { get; set; }
    public string? LanguageServerCommand { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<OutputFormat>))]
public enum OutputFormat
{
    Table,
    Json,
    Jsonl,
    Csv,
    Markdown,
    Xlsx,
}
