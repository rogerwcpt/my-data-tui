using System.Data;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using MyDb.Core.Explain;
using MyDb.Core.Models;
using MyDb.Core.Providers;

namespace MyDb.Sqlite;

/// <summary>
/// Dedicated per-tab SQLite session preserving temp tables, PRAGMA settings, manual transactions,
/// live transaction tracking, EXPLAIN QUERY PLAN, and lazy streaming pagination ("Fetch Next Page").
/// </summary>
public sealed class SqliteTabSession : ITabSession
{
    private readonly ConnectionProfile _profile;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private SqliteConnection? _connection;
    private CancellationTokenSource? _activeCts;
    private SessionTransactionState _txState = SessionTransactionState.Disconnected;

    private SqliteCommand? _parkedCommand;
    private SqliteDataReader? _parkedReader;
    private IReadOnlyList<ColumnMetadata>? _parkedColumns;
    private string?[]? _bufferedNextRow;

    public SqliteTabSession(ConnectionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        _profile = profile;
    }

    public ConnectionProfile Profile => _profile;
    public bool IsConnected => _connection?.State == ConnectionState.Open;
    public SessionTransactionState TransactionState => IsConnected ? _txState : SessionTransactionState.Disconnected;
    public bool HasMoreRows => _parkedReader is not null && !_parkedReader.IsClosed;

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
            await CloseParkedReaderUnsafeAsync().ConfigureAwait(false);
            SqliteConnection conn = await EnsureOpenConnectionAsync(linkedCts.Token).ConfigureAwait(false);

            Stopwatch sw = Stopwatch.StartNew();
            SqliteCommand cmd = new(sql, conn)
            {
                CommandTimeout = options.CommandTimeoutSeconds > 0 ? options.CommandTimeoutSeconds : 30,
            };

            using CancellationTokenRegistration cancelReg = linkedCts.Token.Register(() =>
            {
                try
                {
                    cmd.Cancel();
                }
                catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
                {
                }
            });

            SqliteDataReader? reader = null;
            bool keepReaderParked = false;

            try
            {
                reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, linkedCts.Token).ConfigureAwait(false);

                List<ColumnMetadata> columns = new(reader.FieldCount);
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    columns.Add(SqliteValueFormatter.ReadColumnMetadata(reader, i));
                }

                int maxRows = options.MaxRows > 0 ? options.MaxRows : int.MaxValue;
                List<string?[]> rows = [];
                bool wasTruncated = false;

                if (reader.FieldCount > 0)
                {
                    while (await reader.ReadAsync(linkedCts.Token).ConfigureAwait(false))
                    {
                        string?[] row = ReadRow(reader);
                        if (rows.Count >= maxRows)
                        {
                            wasTruncated = true;
                            _parkedCommand = cmd;
                            _parkedReader = reader;
                            _parkedColumns = columns;
                            _bufferedNextRow = row;
                            keepReaderParked = true;
                            break;
                        }

                        rows.Add(row);
                    }
                }

                if (rows.Count > 0)
                {
                    for (int c = 0; c < columns.Count; c++)
                    {
                        if (!columns[c].IsJson && SqliteValueFormatter.LooksLikeJsonObjectOrArray(rows[0][c]))
                        {
                            columns[c] = columns[c] with { IsJson = true };
                        }
                    }
                }

                int? affected = reader.RecordsAffected >= 0 ? reader.RecordsAffected : null;
                if (!keepReaderParked)
                {
                    await reader.CloseAsync().ConfigureAwait(false);
                    await reader.DisposeAsync().ConfigureAwait(false);
                    await cmd.DisposeAsync().ConfigureAwait(false);
                }

                _txState = TransactionStateTracker.ComputeNext(_txState, sql);
                sw.Stop();

                return new QueryResult
                {
                    Columns = columns,
                    Rows = rows,
                    RecordsAffected = affected,
                    WasTruncated = wasTruncated,
                    ElapsedMs = sw.ElapsedMilliseconds,
                };
            }
            catch
            {
                if (!keepReaderParked)
                {
                    await SafeDisposeReaderAndCommandAsync(reader, cmd).ConfigureAwait(false);
                }

                throw;
            }
        }
        finally
        {
            Volatile.Write(ref _activeCts, null);
            _gate.Release();
        }
    }

    public async Task<QueryResult> FetchNextPageAsync(
        int pageSize = QueryExecutionOptions.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Volatile.Write(ref _activeCts, linkedCts);

        try
        {
            if (_parkedReader is null || _parkedCommand is null || _parkedColumns is null || _parkedReader.IsClosed)
            {
                await CloseParkedReaderUnsafeAsync().ConfigureAwait(false);
                return new QueryResult();
            }

            Stopwatch sw = Stopwatch.StartNew();
            SqliteDataReader reader = _parkedReader;
            IReadOnlyList<ColumnMetadata> columns = _parkedColumns;

            int limit = pageSize > 0 ? pageSize : QueryExecutionOptions.DefaultPageSize;
            List<string?[]> rows = [];
            bool stillHasMore = false;

            if (_bufferedNextRow is not null)
            {
                rows.Add(_bufferedNextRow);
                _bufferedNextRow = null;
            }

            while (await reader.ReadAsync(linkedCts.Token).ConfigureAwait(false))
            {
                string?[] row = ReadRow(reader);
                if (rows.Count >= limit)
                {
                    _bufferedNextRow = row;
                    stillHasMore = true;
                    break;
                }

                rows.Add(row);
            }

            if (!stillHasMore)
            {
                await CloseParkedReaderUnsafeAsync().ConfigureAwait(false);
            }

            sw.Stop();
            return new QueryResult
            {
                Columns = columns,
                Rows = rows,
                WasTruncated = stillHasMore,
                ElapsedMs = sw.ElapsedMilliseconds,
            };
        }
        finally
        {
            Volatile.Write(ref _activeCts, null);
            _gate.Release();
        }
    }

    public async Task<long> DrainRemainingRowsAsync(
        Action<string?[]> onRow,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onRow);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Volatile.Write(ref _activeCts, linkedCts);

        try
        {
            if (_parkedReader is null || _parkedCommand is null || _parkedReader.IsClosed)
            {
                await CloseParkedReaderUnsafeAsync().ConfigureAwait(false);
                return 0;
            }

            SqliteCommand cmd = _parkedCommand;
            SqliteDataReader reader = _parkedReader;

            using CancellationTokenRegistration cancelReg = linkedCts.Token.Register(() =>
            {
                try
                {
                    cmd.Cancel();
                }
                catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
                {
                }
            });

            long drained = 0;
            if (_bufferedNextRow is not null)
            {
                string?[] first = _bufferedNextRow;
                _bufferedNextRow = null;
                onRow(first);
                drained++;
            }

            while (await reader.ReadAsync(linkedCts.Token).ConfigureAwait(false))
            {
                linkedCts.Token.ThrowIfCancellationRequested();
                onRow(ReadRow(reader));
                drained++;
            }

            return drained;
        }
        finally
        {
            await CloseParkedReaderUnsafeAsync().ConfigureAwait(false);
            Volatile.Write(ref _activeCts, null);
            _gate.Release();
        }
    }

    public async Task<StreamedQuerySummary> ExecuteStreamingAsync(
        string sql,
        QueryExecutionOptions options,
        Action<IReadOnlyList<ColumnMetadata>> onColumns,
        Action<string?[]> onRow,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(onColumns);
        ArgumentNullException.ThrowIfNull(onRow);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Volatile.Write(ref _activeCts, linkedCts);

        try
        {
            await CloseParkedReaderUnsafeAsync().ConfigureAwait(false);
            SqliteConnection conn = await EnsureOpenConnectionAsync(linkedCts.Token).ConfigureAwait(false);
            StreamedQuerySummary summary = await SqliteQueryExecutor
                .ExecuteStreamingOnConnectionAsync(conn, sql, options, onColumns, onRow, linkedCts.Token)
                .ConfigureAwait(false);
            _txState = TransactionStateTracker.ComputeNext(_txState, sql);
            return summary;
        }
        finally
        {
            Volatile.Write(ref _activeCts, null);
            _gate.Release();
        }
    }

    public async Task<ExplainPlanResult> ExplainAsync(
        string sql,
        bool analyze = false,
        int commandTimeoutSeconds = 30,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await CloseParkedReaderUnsafeAsync().ConfigureAwait(false);
            SqliteConnection conn = await EnsureOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            return await SqliteQueryExecutor.ExplainOnConnectionAsync(conn, sql, commandTimeoutSeconds, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<QueryResult> CommitAsync(CancellationToken cancellationToken = default)
        => await ExecuteAsync("COMMIT;", new QueryExecutionOptions(MaxRows: 1, CommandTimeoutSeconds: 15), cancellationToken).ConfigureAwait(false);

    public async Task<QueryResult> RollbackAsync(CancellationToken cancellationToken = default)
        => await ExecuteAsync("ROLLBACK;", new QueryExecutionOptions(MaxRows: 1, CommandTimeoutSeconds: 15), cancellationToken).ConfigureAwait(false);

    private static string?[] ReadRow(SqliteDataReader reader)
    {
        string?[] row = new string?[reader.FieldCount];
        for (int i = 0; i < reader.FieldCount; i++)
        {
            row[i] = SqliteValueFormatter.FormatCell(reader, i);
        }

        return row;
    }

    private async Task CloseParkedReaderUnsafeAsync()
    {
        SqliteDataReader? reader = _parkedReader;
        SqliteCommand? cmd = _parkedCommand;
        _parkedReader = null;
        _parkedCommand = null;
        _parkedColumns = null;
        _bufferedNextRow = null;

        await SafeDisposeReaderAndCommandAsync(reader, cmd).ConfigureAwait(false);
    }

    private static async Task SafeDisposeReaderAndCommandAsync(SqliteDataReader? reader, SqliteCommand? cmd)
    {
        if (reader is not null)
        {
            try
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }
            catch (SqliteException)
            {
            }
        }

        if (cmd is not null)
        {
            await cmd.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<SqliteConnection> EnsureOpenConnectionAsync(CancellationToken cancellationToken)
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

        string connString = SqliteConnectionStringFactory.Build(_profile);
        SqliteConnection conn = new(connString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        if (_profile.ReadOnly)
        {
            await using SqliteCommand pragma = new("PRAGMA query_only = ON;", conn);
            await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        _connection = conn;
        _txState = SessionTransactionState.Idle;
        return conn;
    }

    public async ValueTask DisposeAsync()
    {
        CancelActiveQuery();
        await CloseParkedReaderUnsafeAsync().ConfigureAwait(false);

        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
            _connection = null;
        }

        _txState = SessionTransactionState.Disconnected;
        _gate.Dispose();
    }
}
