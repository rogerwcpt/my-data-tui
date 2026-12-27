namespace MyDb.Core.Models;

public sealed record ColumnMetadata(
    string Name,
    string DataTypeName,
    bool IsJson = false,
    bool IsNumeric = false);

public sealed record QueryExecutionOptions(
    int MaxRows = QueryExecutionOptions.DefaultPageSize,
    int CommandTimeoutSeconds = 30,
    bool ReadOnly = false)
{
    /// <summary>
    /// Default DataGrip-style page size fetched per query/page in interactive views.
    /// </summary>
    public const int DefaultPageSize = 500;
}

public sealed record StreamedQuerySummary(
    IReadOnlyList<ColumnMetadata> Columns,
    long RowCount,
    long ElapsedMs);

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

public enum SessionTransactionState
{
    Disconnected,
    Idle,
    InTransaction,
    Aborted,
}

public interface IQueryExecutor
{
    Task<QueryResult> ExecuteAsync(
        ConnectionProfile profile,
        string sql,
        QueryExecutionOptions options,
        string? passwordOverride = null,
        CancellationToken cancellationToken = default);

    Task<StreamedQuerySummary> ExecuteStreamingAsync(
        ConnectionProfile profile,
        string sql,
        QueryExecutionOptions options,
        Action<IReadOnlyList<ColumnMetadata>> onColumns,
        Action<string?[]> onRow,
        string? passwordOverride = null,
        CancellationToken cancellationToken = default);
}
