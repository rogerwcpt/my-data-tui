using MyDb.Core.Explain;
using MyDb.Core.Models;
using MyDb.Schema;

namespace MyDb.Core.Providers;

/// <summary>
/// Introspects database metadata into an immutable, driver-free SchemaSnapshot.
/// </summary>
public interface ISchemaIntrospector
{
    Task<SchemaSnapshot> IntrospectAsync(
        ConnectionProfile profile,
        string? passwordOverride = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Dedicated per-tab database session preserving session state (temp tables, manual transactions,
/// live transaction tracking, EXPLAIN plans, and lazy streaming pagination).
/// </summary>
public interface ITabSession : IAsyncDisposable
{
    ConnectionProfile Profile { get; }
    bool IsConnected { get; }
    SessionTransactionState TransactionState { get; }
    bool HasMoreRows { get; }

    void CancelActiveQuery();

    Task<QueryResult> ExecuteAsync(
        string sql,
        QueryExecutionOptions options,
        CancellationToken cancellationToken = default);

    Task<QueryResult> FetchNextPageAsync(
        int pageSize = QueryExecutionOptions.DefaultPageSize,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams all remaining rows from the parked reader directly to <paramref name="onRow"/>
    /// without buffering the entire result set in memory, then closes the parked reader.
    /// </summary>
    Task<long> DrainRemainingRowsAsync(
        Action<string?[]> onRow,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes a SQL query on this tab session and streams every row directly to <paramref name="onRow"/>
    /// (use <see cref="QueryExecutionOptions.MaxRows"/> = 0 for unlimited / full result set export).
    /// </summary>
    Task<StreamedQuerySummary> ExecuteStreamingAsync(
        string sql,
        QueryExecutionOptions options,
        Action<IReadOnlyList<ColumnMetadata>> onColumns,
        Action<string?[]> onRow,
        CancellationToken cancellationToken = default);

    Task<ExplainPlanResult> ExplainAsync(
        string sql,
        bool analyze = false,
        int commandTimeoutSeconds = 30,
        CancellationToken cancellationToken = default);

    Task<QueryResult> CommitAsync(CancellationToken cancellationToken = default);
    Task<QueryResult> RollbackAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Pluggable database dialect provider bundling pooled execution, schema introspection,
/// query plan analysis, and dedicated per-tab sessions.
/// </summary>
public interface IDatabaseProvider : IAsyncDisposable
{
    DatabaseDialect Dialect { get; }
    string DisplayName { get; }
    string VersionQuery { get; }
    bool RequiresPassword { get; }

    IQueryExecutor Executor { get; }
    ISchemaIntrospector Introspector { get; }

    ITabSession CreateTabSession(ConnectionProfile profile, string? passwordOverride = null);

    Task<ExplainPlanResult> ExplainAsync(
        ConnectionProfile profile,
        string sql,
        bool analyze = false,
        int commandTimeoutSeconds = 30,
        string? passwordOverride = null,
        CancellationToken cancellationToken = default);
}
