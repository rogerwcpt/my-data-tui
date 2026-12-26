using System.Data;
using MyDb.Core.Models;
using Npgsql;

namespace MyDb.Postgres;

/// <summary>
/// Dedicated per-tab PostgreSQL session preserving search_path, temporary tables, and manual transactions.
/// </summary>
public sealed class PostgresTabSession : IAsyncDisposable
{
    private readonly ConnectionProfile _profile;
    private readonly string? _passwordOverride;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private NpgsqlConnection? _connection;
    private CancellationTokenSource? _activeCts;

    public PostgresTabSession(ConnectionProfile profile, string? passwordOverride = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        _profile = profile;
        _passwordOverride = passwordOverride;
    }

    public ConnectionProfile Profile => _profile;
    public bool IsConnected => _connection?.State == ConnectionState.Open;

    public void CancelActiveQuery()
    {
        CancellationTokenSource? cts = Volatile.Read(ref _activeCts);
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async Task<QueryResult> ExecuteAsync(
        string sql,
        QueryExecutionOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Volatile.Write(ref _activeCts, linkedCts);

        try
        {
            NpgsqlConnection conn = await EnsureOpenConnectionAsync(linkedCts.Token).ConfigureAwait(false);

            // For readOnly profiles, set session default_transaction_read_only = on (done on connect)
            // rather than wrapping in a transaction so explicit queries remain clean, while still enforcing read-only.
            // If options.ReadOnly is explicitly requested on a non-readonly profile, wrap in a read-only tx.
            bool wrapReadOnlyTx = !_profile.ReadOnly && options.ReadOnly;
            return await PostgresQueryExecutor.ExecuteOnConnectionAsync(
                conn,
                sql,
                options,
                wrapReadOnlyTx,
                linkedCts.Token).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _activeCts, null);
            _gate.Release();
        }
    }

    private async Task<NpgsqlConnection> EnsureOpenConnectionAsync(CancellationToken cancellationToken)
    {
        if (_connection is { State: ConnectionState.Open })
        {
            return _connection;
        }

        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
            _connection = null;
        }

        string connString = ConnectionStringFactory.Build(_profile, _passwordOverride);
        NpgsqlConnection conn = new(connString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        if (_profile.ReadOnly)
        {
            await using NpgsqlCommand cmd = new("SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY", conn);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        _connection = conn;
        return conn;
    }

    public async ValueTask DisposeAsync()
    {
        CancelActiveQuery();
        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
            _connection = null;
        }

        _gate.Dispose();
    }
}
