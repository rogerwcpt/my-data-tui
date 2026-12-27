using MyDb.Core.Explain;
using MyDb.Core.Models;
using MyDb.Core.Providers;

namespace MyDb.Sqlite;

/// <summary>
/// Pluggable SQLite database provider backed by Microsoft.Data.Sqlite.
/// </summary>
public sealed class SqliteDatabaseProvider : IDatabaseProvider
{
    private readonly SqliteQueryExecutor _executor = new();
    private readonly SqliteSchemaIntrospector _introspector = new();

    public DatabaseDialect Dialect => DatabaseDialect.Sqlite;
    public string DisplayName => "SQLite";
    public string VersionQuery => "SELECT 'SQLite ' || sqlite_version()";
    public bool RequiresPassword => false;

    public IQueryExecutor Executor => _executor;
    public ISchemaIntrospector Introspector => _introspector;

    public ITabSession CreateTabSession(ConnectionProfile profile, string? passwordOverride = null)
        => new SqliteTabSession(profile);

    public Task<ExplainPlanResult> ExplainAsync(
        ConnectionProfile profile,
        string sql,
        bool analyze = false,
        int commandTimeoutSeconds = 30,
        string? passwordOverride = null,
        CancellationToken cancellationToken = default)
        => SqliteQueryExecutor.ExplainAsync(profile, sql, analyze, commandTimeoutSeconds, cancellationToken);

    public ValueTask DisposeAsync() => _executor.DisposeAsync();
}
