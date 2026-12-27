using MyDb.Core.Explain;
using MyDb.Core.Models;
using MyDb.Core.Providers;

namespace MyDb.Postgres;

/// <summary>
/// Pluggable PostgreSQL database provider backed by Npgsql 11.
/// </summary>
public sealed class PostgresDatabaseProvider : IDatabaseProvider
{
    private readonly PostgresQueryExecutor _executor;
    private readonly PostgresSchemaIntrospector _introspector;

    public PostgresDatabaseProvider()
    {
        _executor = new PostgresQueryExecutor();
        _introspector = new PostgresSchemaIntrospector(_executor);
    }

    public DatabaseDialect Dialect => DatabaseDialect.Postgres;
    public string DisplayName => "PostgreSQL";
    public string VersionQuery => "SELECT version()";
    public bool RequiresPassword => true;

    public IQueryExecutor Executor => _executor;
    public ISchemaIntrospector Introspector => _introspector;

    public ITabSession CreateTabSession(ConnectionProfile profile, string? passwordOverride = null)
        => new PostgresTabSession(profile, passwordOverride);

    public Task<ExplainPlanResult> ExplainAsync(
        ConnectionProfile profile,
        string sql,
        bool analyze = false,
        int commandTimeoutSeconds = 30,
        string? passwordOverride = null,
        CancellationToken cancellationToken = default)
        => _executor.ExplainAsync(profile, sql, analyze, commandTimeoutSeconds, passwordOverride, cancellationToken);

    public ValueTask DisposeAsync() => _executor.DisposeAsync();
}
