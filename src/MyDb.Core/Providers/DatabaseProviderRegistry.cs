using MyDb.Core.Explain;
using MyDb.Core.Models;
using MyDb.Schema;

namespace MyDb.Core.Providers;

/// <summary>
/// Registry dispatching database operations to the matching dialect provider.
/// </summary>
public sealed class DatabaseProviderRegistry : IQueryExecutor, IAsyncDisposable
{
    private readonly Dictionary<DatabaseDialect, IDatabaseProvider> _providers = [];

    public DatabaseProviderRegistry(IEnumerable<IDatabaseProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        foreach (IDatabaseProvider provider in providers)
        {
            _providers[provider.Dialect] = provider;
        }
    }

    public IReadOnlyCollection<DatabaseDialect> SupportedDialects => _providers.Keys;

    public bool TryGetProvider(DatabaseDialect dialect, out IDatabaseProvider? provider)
        => _providers.TryGetValue(dialect, out provider);

    public IDatabaseProvider GetProvider(DatabaseDialect dialect)
    {
        if (_providers.TryGetValue(dialect, out IDatabaseProvider? provider))
        {
            return provider;
        }

        throw new NotSupportedException($"Database dialect '{dialect}' is not registered.");
    }

    public IDatabaseProvider GetProvider(ConnectionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return GetProvider(profile.Dialect);
    }

    public Task<QueryResult> ExecuteAsync(
        ConnectionProfile profile,
        string sql,
        QueryExecutionOptions options,
        string? passwordOverride = null,
        CancellationToken cancellationToken = default)
        => GetProvider(profile).Executor.ExecuteAsync(profile, sql, options, passwordOverride, cancellationToken);

    public Task<StreamedQuerySummary> ExecuteStreamingAsync(
        ConnectionProfile profile,
        string sql,
        QueryExecutionOptions options,
        Action<IReadOnlyList<ColumnMetadata>> onColumns,
        Action<string?[]> onRow,
        string? passwordOverride = null,
        CancellationToken cancellationToken = default)
        => GetProvider(profile).Executor.ExecuteStreamingAsync(
            profile,
            sql,
            options,
            onColumns,
            onRow,
            passwordOverride,
            cancellationToken);

    public Task<SchemaSnapshot> IntrospectAsync(
        ConnectionProfile profile,
        string? passwordOverride = null,
        CancellationToken cancellationToken = default)
        => GetProvider(profile).Introspector.IntrospectAsync(profile, passwordOverride, cancellationToken);

    public Task<ExplainPlanResult> ExplainAsync(
        ConnectionProfile profile,
        string sql,
        bool analyze = false,
        int commandTimeoutSeconds = 30,
        string? passwordOverride = null,
        CancellationToken cancellationToken = default)
        => GetProvider(profile).ExplainAsync(profile, sql, analyze, commandTimeoutSeconds, passwordOverride, cancellationToken);

    public ITabSession CreateTabSession(ConnectionProfile profile, string? passwordOverride = null)
        => GetProvider(profile).CreateTabSession(profile, passwordOverride);

    public async ValueTask DisposeAsync()
    {
        foreach (IDatabaseProvider provider in _providers.Values)
        {
            await provider.DisposeAsync().ConfigureAwait(false);
        }

        _providers.Clear();
    }
}
