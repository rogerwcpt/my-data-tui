namespace MyDb.Core.Models;

public sealed record ColumnMetadata(
    string Name,
    string DataTypeName,
    bool IsJson = false,
    bool IsNumeric = false);

public sealed record QueryExecutionOptions(
    int MaxRows = 1000,
    int CommandTimeoutSeconds = 30,
    bool ReadOnly = false);

public sealed record QueryResult
{
    public IReadOnlyList<ColumnMetadata> Columns { get; init; } = [];
    public IReadOnlyList<string?[]> Rows { get; init; } = [];
    public int? RecordsAffected { get; init; }
    public bool WasTruncated { get; init; }
    public long ElapsedMs { get; init; }
    public string? Notice { get; init; }
}

public sealed record QueryHistoryEntry
{
    public required DateTimeOffset Timestamp { get; init; }
    public required string Profile { get; init; }
    public required string Database { get; init; }
    public required string Sql { get; init; }
    public long ElapsedMs { get; init; }
    public int Rows { get; init; }
    public bool Ok { get; init; }
    public string? Error { get; init; }
}

public interface IQueryExecutor
{
    Task<QueryResult> ExecuteAsync(
        ConnectionProfile profile,
        string sql,
        QueryExecutionOptions options,
        string? passwordOverride = null,
        CancellationToken cancellationToken = default);
}
