using System.Text.Json.Serialization;

namespace MyDb.Completion.Lsp;

[JsonConverter(typeof(JsonStringEnumConverter<SqlDiagnosticSeverity>))]
public enum SqlDiagnosticSeverity
{
    Error = 1,
    Warning = 2,
    Information = 3,
    Hint = 4,
}

public sealed record SqlDiagnostic(
    int Line,
    int Character,
    int EndLine,
    int EndCharacter,
    SqlDiagnosticSeverity Severity,
    string Message,
    string? Code = null,
    string? Source = null)
{
    public string FormatSummary()
    {
        string sev = Severity switch
        {
            SqlDiagnosticSeverity.Error => "ERR",
            SqlDiagnosticSeverity.Warning => "WARN",
            SqlDiagnosticSeverity.Information => "INFO",
            _ => "HINT",
        };

        string codePart = string.IsNullOrWhiteSpace(Code) ? string.Empty : $" [{Code}]";
        return $"[{sev}] L{Line + 1}:{Character + 1}{codePart} {Message}";
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SqlDiagnostic))]
[JsonSerializable(typeof(IReadOnlyList<SqlDiagnostic>))]
public partial class SqlDiagnosticJsonContext : JsonSerializerContext;
