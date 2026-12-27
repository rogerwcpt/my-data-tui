using System.Data;
using System.Diagnostics;
using MyDb.Core.Explain;
using MyDb.Core.Models;
using Npgsql;

namespace MyDb.Postgres;

public enum SessionTransactionState
{
    Disconnected,
    Idle,
    InTransaction,
    Aborted,
}

/// <summary>
/// Dedicated per-tab PostgreSQL session preserving search_path, temporary tables, manual transactions,
/// live transaction state tracking, EXPLAIN execution, and lazy streaming pagination ("Fetch Next Page").
/// </summary>
public sealed class PostgresTabSession : IAsyncDisposable
{
    private readonly ConnectionProfile _profile;
    private readonly string? _passwordOverride;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private NpgsqlConnection? _connection;
    private CancellationTokenSource? _activeCts;
    private SessionTransactionState _txState = SessionTransactionState.Disconnected;

    // Parked open reader state for lazy server-side pagination beyond MaxRows
    private NpgsqlCommand? _parkedCommand;
    private NpgsqlDataReader? _parkedReader;
    private IReadOnlyList<ColumnMetadata>? _parkedColumns;
    private string?[]? _bufferedNextRow;

    public PostgresTabSession(ConnectionProfile profile, string? passwordOverride = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        _profile = profile;
        _passwordOverride = passwordOverride;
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
            NpgsqlConnection conn = await EnsureOpenConnectionAsync(linkedCts.Token).ConfigureAwait(false);

            Stopwatch sw = Stopwatch.StartNew();
            NpgsqlCommand cmd = new(sql, conn)
            {
                CommandTimeout = options.CommandTimeoutSeconds > 0 ? options.CommandTimeoutSeconds : 30,
            };

            using CancellationTokenRegistration cancelReg = linkedCts.Token.Register(() =>
            {
                try
                {
                    cmd.Cancel();
                }
                catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
                {
                }
            });

            NpgsqlDataReader? reader = null;
            bool keepReaderParked = false;

            try
            {
                reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, linkedCts.Token).ConfigureAwait(false);

                List<ColumnMetadata> columns = new(reader.FieldCount);
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    columns.Add(PostgresValueFormatter.ReadColumnMetadata(reader, i));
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
                            // Park the active reader + peeked row so FetchNextPageAsync can stream seamlessly.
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

                int? affected = reader.RecordsAffected >= 0 ? reader.RecordsAffected : null;
                if (!keepReaderParked)
                {
                    await reader.CloseAsync().ConfigureAwait(false);
                    await reader.DisposeAsync().ConfigureAwait(false);
                    await cmd.DisposeAsync().ConfigureAwait(false);
                }

                UpdateTransactionStateAfterSuccess(sql);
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
            catch (PostgresException ex)
            {
                if (!keepReaderParked)
                {
                    await SafeDisposeReaderAndCommandAsync(reader, cmd).ConfigureAwait(false);
                }

                UpdateTransactionStateAfterError(ex);
                throw;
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

    /// <summary>
    /// Streams the next page of rows from the parked NpgsqlDataReader without re-executing the query.
    /// </summary>
    public async Task<QueryResult> FetchNextPageAsync(
        int pageSize = 1000,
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
            NpgsqlCommand cmd = _parkedCommand;
            NpgsqlDataReader reader = _parkedReader;
            IReadOnlyList<ColumnMetadata> columns = _parkedColumns;

            using CancellationTokenRegistration cancelReg = linkedCts.Token.Register(() =>
            {
                try
                {
                    cmd.Cancel();
                }
                catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
                {
                }
            });

            int limit = pageSize > 0 ? pageSize : 1000;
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

    public async Task<ExplainPlanResult> ExplainAsync(
        string sql,
        bool analyze = false,
        int commandTimeoutSeconds = 30,
        CancellationToken cancellationToken = default)
    {
        string explainSql = PostgresQueryExecutor.BuildExplainSql(sql, analyze);
        QueryResult result = await ExecuteAsync(
            explainSql,
            new QueryExecutionOptions(MaxRows: 10, CommandTimeoutSeconds: commandTimeoutSeconds, ReadOnly: _profile.ReadOnly),
            cancellationToken).ConfigureAwait(false);

        string json = string.Join("\n", result.Rows.Select(static r => r.Length > 0 ? r[0] : null).Where(static s => !string.IsNullOrWhiteSpace(s)));
        return ExplainPlanParser.Parse(json);
    }

    public async Task<QueryResult> CommitAsync(CancellationToken cancellationToken = default)
        => await ExecuteAsync("COMMIT;", new QueryExecutionOptions(MaxRows: 1, CommandTimeoutSeconds: 15), cancellationToken).ConfigureAwait(false);

    public async Task<QueryResult> RollbackAsync(CancellationToken cancellationToken = default)
        => await ExecuteAsync("ROLLBACK;", new QueryExecutionOptions(MaxRows: 1, CommandTimeoutSeconds: 15), cancellationToken).ConfigureAwait(false);

    public static SessionTransactionState ComputeNextTransactionState(
        SessionTransactionState current,
        string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return current;
        }

        SessionTransactionState state = current == SessionTransactionState.Disconnected
            ? SessionTransactionState.Idle
            : current;

        // Scan top-level statement verbs in sequence to track manual BEGIN/COMMIT/ROLLBACK.
        string[] statements = sql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string stmt in statements)
        {
            string normalized = StripLeadingCommentsAndWhitespace(stmt);
            if (string.IsNullOrEmpty(normalized))
            {
                continue;
            }

            if (StartsWithWord(normalized, "BEGIN") || StartsWithWord(normalized, "START"))
            {
                state = SessionTransactionState.InTransaction;
            }
            else if (StartsWithWord(normalized, "COMMIT") || StartsWithWord(normalized, "END"))
            {
                state = SessionTransactionState.Idle;
            }
            else if (StartsWithWord(normalized, "ROLLBACK"))
            {
                // ROLLBACK TO [SAVEPOINT] keeps the outer transaction open.
                string rest = normalized["ROLLBACK".Length..].TrimStart();
                if (!StartsWithWord(rest, "TO"))
                {
                    state = SessionTransactionState.Idle;
                }
            }
        }

        return state;
    }

    private void UpdateTransactionStateAfterSuccess(string sql)
        => _txState = ComputeNextTransactionState(_txState, sql);

    private void UpdateTransactionStateAfterError(PostgresException ex)
    {
        if (ex.SqlState == "25P02" || _txState == SessionTransactionState.InTransaction)
        {
            _txState = SessionTransactionState.Aborted;
        }
    }

    private static string StripLeadingCommentsAndWhitespace(string sql)
    {
        int i = 0;
        int len = sql.Length;
        while (i < len)
        {
            if (char.IsWhiteSpace(sql[i]))
            {
                i++;
                continue;
            }

            if (sql[i] == '-' && i + 1 < len && sql[i + 1] == '-')
            {
                i += 2;
                while (i < len && sql[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            if (sql[i] == '/' && i + 1 < len && sql[i + 1] == '*')
            {
                i += 2;
                int depth = 1;
                while (i < len && depth > 0)
                {
                    if (sql[i] == '/' && i + 1 < len && sql[i + 1] == '*')
                    {
                        depth++;
                        i += 2;
                    }
                    else if (sql[i] == '*' && i + 1 < len && sql[i + 1] == '/')
                    {
                        depth--;
                        i += 2;
                    }
                    else
                    {
                        i++;
                    }
                }

                continue;
            }

            break;
        }

        return i < len ? sql[i..] : string.Empty;
    }

    private static bool StartsWithWord(string text, string keyword)
    {
        if (!text.StartsWith(keyword, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return text.Length == keyword.Length || !char.IsLetterOrDigit(text[keyword.Length]);
    }

    private static string?[] ReadRow(NpgsqlDataReader reader)
    {
        string?[] row = new string?[reader.FieldCount];
        for (int i = 0; i < reader.FieldCount; i++)
        {
            row[i] = PostgresValueFormatter.FormatCell(reader, i);
        }

        return row;
    }

    private async Task CloseParkedReaderUnsafeAsync()
    {
        NpgsqlDataReader? reader = _parkedReader;
        NpgsqlCommand? cmd = _parkedCommand;
        _parkedReader = null;
        _parkedCommand = null;
        _parkedColumns = null;
        _bufferedNextRow = null;

        if (cmd is not null && reader is not null && !reader.IsClosed)
        {
            try
            {
                cmd.Cancel();
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
            {
            }
        }

        await SafeDisposeReaderAndCommandAsync(reader, cmd).ConfigureAwait(false);
    }

    private static async Task SafeDisposeReaderAndCommandAsync(NpgsqlDataReader? reader, NpgsqlCommand? cmd)
    {
        if (reader is not null)
        {
            try
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }
            catch (NpgsqlException)
            {
            }
        }

        if (cmd is not null)
        {
            await cmd.DisposeAsync().ConfigureAwait(false);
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
