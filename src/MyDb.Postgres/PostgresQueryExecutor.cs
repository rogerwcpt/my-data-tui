using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using MyDb.Core.Models;
using Npgsql;

namespace MyDb.Postgres;

/// <summary>
/// Pooled PostgreSQL query executor backed by NpgsqlDataSource, ideal for CLI runs and background introspection.
/// </summary>
public sealed class PostgresQueryExecutor : IQueryExecutor, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, NpgsqlDataSource> _dataSources = new(StringComparer.Ordinal);

    public NpgsqlDataSource GetDataSource(ConnectionProfile profile, string? passwordOverride = null)
    {
        string connString = ConnectionStringFactory.Build(profile, passwordOverride);
        return _dataSources.GetOrAdd(connString, static cs => NpgsqlDataSource.Create(cs));
    }

    public async Task<QueryResult> ExecuteAsync(
        ConnectionProfile profile,
        string sql,
        QueryExecutionOptions options,
        string? passwordOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(options);

        NpgsqlDataSource dataSource = GetDataSource(profile, passwordOverride);
        await using NpgsqlConnection conn = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        bool enforceReadOnly = profile.ReadOnly || options.ReadOnly;
        return await ExecuteOnConnectionAsync(conn, sql, options, enforceReadOnly, cancellationToken).ConfigureAwait(false);
    }

    public async Task<StreamedQuerySummary> ExecuteStreamingAsync(
        ConnectionProfile profile,
        string sql,
        QueryExecutionOptions options,
        Action<IReadOnlyList<ColumnMetadata>> onColumns,
        Action<string?[]> onRow,
        string? passwordOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(onColumns);
        ArgumentNullException.ThrowIfNull(onRow);

        NpgsqlDataSource dataSource = GetDataSource(profile, passwordOverride);
        await using NpgsqlConnection conn = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        bool enforceReadOnly = profile.ReadOnly || options.ReadOnly;
        return await ExecuteStreamingOnConnectionAsync(conn, sql, options, enforceReadOnly, onColumns, onRow, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MyDb.Core.Explain.ExplainPlanResult> ExplainAsync(
        ConnectionProfile profile,
        string sql,
        bool analyze = false,
        int commandTimeoutSeconds = 30,
        string? passwordOverride = null,
        CancellationToken cancellationToken = default)
    {
        string explainSql = BuildExplainSql(sql, analyze);
        QueryResult result = await ExecuteAsync(
            profile,
            explainSql,
            new QueryExecutionOptions(MaxRows: 10, CommandTimeoutSeconds: commandTimeoutSeconds, ReadOnly: profile.ReadOnly || !analyze),
            passwordOverride,
            cancellationToken).ConfigureAwait(false);

        string json = string.Join("\n", result.Rows.Select(static r => r.Length > 0 ? r[0] : null).Where(static s => !string.IsNullOrWhiteSpace(s)));
        return MyDb.Core.Explain.ExplainPlanParser.Parse(json);
    }

    public static string BuildExplainSql(string sql, bool analyze)
    {
        string trimmed = sql.Trim().TrimEnd(';');
        string opts = analyze ? "ANALYZE, BUFFERS, FORMAT JSON" : "FORMAT JSON";
        return $"EXPLAIN ({opts}) {trimmed}";
    }

    internal static async Task<QueryResult> ExecuteOnConnectionAsync(
        NpgsqlConnection connection,
        string sql,
        QueryExecutionOptions options,
        bool enforceReadOnlyTransaction,
        CancellationToken cancellationToken)
    {
        Stopwatch sw = Stopwatch.StartNew();
        NpgsqlTransaction? readOnlyTx = null;

        try
        {
            if (enforceReadOnlyTransaction)
            {
                readOnlyTx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
                await using NpgsqlCommand roCmd = new("SET TRANSACTION READ ONLY", connection, readOnlyTx);
                await roCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using NpgsqlCommand cmd = new(sql, connection, readOnlyTx)
            {
                CommandTimeout = options.CommandTimeoutSeconds > 0 ? options.CommandTimeoutSeconds : 30,
            };

            using CancellationTokenRegistration cancelReg = cancellationToken.Register(() =>
            {
                try
                {
                    cmd.Cancel();
                }
                catch (NpgsqlException)
                {
                    // Connection may already be closed or idle.
                }
                catch (InvalidOperationException)
                {
                    // Command not currently executing.
                }
            });

            await using NpgsqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false);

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
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (rows.Count >= maxRows)
                    {
                        wasTruncated = true;
                        // Cancel remaining server rows so huge scans stop immediately.
                        try
                        {
                            cmd.Cancel();
                        }
                        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
                        {
                        }

                        break;
                    }

                    string?[] row = new string?[reader.FieldCount];
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        row[i] = PostgresValueFormatter.FormatCell(reader, i);
                    }

                    rows.Add(row);
                }
            }

            int? affected = reader.RecordsAffected >= 0 ? reader.RecordsAffected : null;
            await reader.CloseAsync().ConfigureAwait(false);

            if (readOnlyTx is not null)
            {
                await readOnlyTx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                await readOnlyTx.DisposeAsync().ConfigureAwait(false);
                readOnlyTx = null;
            }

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
        finally
        {
            if (readOnlyTx is not null)
            {
                try
                {
                    await readOnlyTx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
                {
                }

                await readOnlyTx.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    internal static async Task<StreamedQuerySummary> ExecuteStreamingOnConnectionAsync(
        NpgsqlConnection connection,
        string sql,
        QueryExecutionOptions options,
        bool enforceReadOnlyTransaction,
        Action<IReadOnlyList<ColumnMetadata>> onColumns,
        Action<string?[]> onRow,
        CancellationToken cancellationToken)
    {
        Stopwatch sw = Stopwatch.StartNew();
        NpgsqlTransaction? readOnlyTx = null;

        try
        {
            if (enforceReadOnlyTransaction)
            {
                readOnlyTx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
                await using NpgsqlCommand roCmd = new("SET TRANSACTION READ ONLY", connection, readOnlyTx);
                await roCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using NpgsqlCommand cmd = new(sql, connection, readOnlyTx)
            {
                CommandTimeout = options.CommandTimeoutSeconds >= 0 ? options.CommandTimeoutSeconds : 30,
            };

            using CancellationTokenRegistration cancelReg = cancellationToken.Register(() =>
            {
                try
                {
                    cmd.Cancel();
                }
                catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
                {
                }
            });

            await using NpgsqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false);

            List<ColumnMetadata> columns = new(reader.FieldCount);
            for (int i = 0; i < reader.FieldCount; i++)
            {
                columns.Add(PostgresValueFormatter.ReadColumnMetadata(reader, i));
            }

            onColumns(columns);

            long maxRows = options.MaxRows > 0 ? options.MaxRows : long.MaxValue;
            long rowCount = 0;

            if (reader.FieldCount > 0)
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (rowCount >= maxRows)
                    {
                        try
                        {
                            cmd.Cancel();
                        }
                        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
                        {
                        }

                        break;
                    }

                    string?[] row = new string?[reader.FieldCount];
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        row[i] = PostgresValueFormatter.FormatCell(reader, i);
                    }

                    onRow(row);
                    rowCount++;
                }
            }

            await reader.CloseAsync().ConfigureAwait(false);

            if (readOnlyTx is not null)
            {
                await readOnlyTx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                await readOnlyTx.DisposeAsync().ConfigureAwait(false);
                readOnlyTx = null;
            }

            sw.Stop();
            return new StreamedQuerySummary(columns, rowCount, sw.ElapsedMilliseconds);
        }
        finally
        {
            if (readOnlyTx is not null)
            {
                try
                {
                    await readOnlyTx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
                {
                }

                await readOnlyTx.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (NpgsqlDataSource ds in _dataSources.Values)
        {
            await ds.DisposeAsync().ConfigureAwait(false);
        }

        _dataSources.Clear();
    }
}
