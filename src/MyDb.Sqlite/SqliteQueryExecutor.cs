using System.Data;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using MyDb.Core.Explain;
using MyDb.Core.Models;

namespace MyDb.Sqlite;

/// <summary>
/// SQLite query executor supporting read-only enforcement, row caps, cancellation, and EXPLAIN QUERY PLAN.
/// </summary>
public sealed class SqliteQueryExecutor : IQueryExecutor, IAsyncDisposable
{
    public async Task<QueryResult> ExecuteAsync(
        ConnectionProfile profile,
        string sql,
        QueryExecutionOptions options,
        string? passwordOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(options);

        bool enforceReadOnly = profile.ReadOnly || options.ReadOnly;
        string connString = SqliteConnectionStringFactory.Build(profile, readOnlyOverride: enforceReadOnly);

        await using SqliteConnection conn = new(connString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        if (enforceReadOnly)
        {
            await using SqliteCommand pragma = new("PRAGMA query_only = ON;", conn);
            await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return await ExecuteOnConnectionAsync(conn, sql, options, cancellationToken).ConfigureAwait(false);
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

        bool enforceReadOnly = profile.ReadOnly || options.ReadOnly;
        string connString = SqliteConnectionStringFactory.Build(profile, readOnlyOverride: enforceReadOnly);

        await using SqliteConnection conn = new(connString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        if (enforceReadOnly)
        {
            await using SqliteCommand pragma = new("PRAGMA query_only = ON;", conn);
            await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return await ExecuteStreamingOnConnectionAsync(conn, sql, options, onColumns, onRow, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<ExplainPlanResult> ExplainAsync(
        ConnectionProfile profile,
        string sql,
        bool analyze = false,
        int commandTimeoutSeconds = 30,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        string connString = SqliteConnectionStringFactory.Build(profile, readOnlyOverride: true);
        await using SqliteConnection conn = new(connString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        return await ExplainOnConnectionAsync(conn, sql, commandTimeoutSeconds, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<ExplainPlanResult> ExplainOnConnectionAsync(
        SqliteConnection connection,
        string sql,
        int commandTimeoutSeconds,
        CancellationToken cancellationToken)
    {
        string trimmed = sql.Trim().TrimEnd(';');
        await using SqliteCommand cmd = new($"EXPLAIN QUERY PLAN {trimmed}", connection)
        {
            CommandTimeout = commandTimeoutSeconds > 0 ? commandTimeoutSeconds : 30,
        };

        List<SqliteExplainParser.RawPlanRow> rows = [];
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            int id = reader.FieldCount > 0 && !reader.IsDBNull(0) ? reader.GetInt32(0) : 0;
            int parent = reader.FieldCount > 1 && !reader.IsDBNull(1) ? reader.GetInt32(1) : 0;
            string detail = reader.FieldCount > 3 && !reader.IsDBNull(3)
                ? reader.GetString(3)
                : (reader.FieldCount > 0 && !reader.IsDBNull(reader.FieldCount - 1) ? reader.GetString(reader.FieldCount - 1) : string.Empty);

            rows.Add(new SqliteExplainParser.RawPlanRow(id, parent, detail));
        }

        return SqliteExplainParser.Parse(rows);
    }

    internal static async Task<QueryResult> ExecuteOnConnectionAsync(
        SqliteConnection connection,
        string sql,
        QueryExecutionOptions options,
        CancellationToken cancellationToken)
    {
        Stopwatch sw = Stopwatch.StartNew();

        await using SqliteCommand cmd = new(sql, connection)
        {
            CommandTimeout = options.CommandTimeoutSeconds > 0 ? options.CommandTimeoutSeconds : 30,
        };

        using CancellationTokenRegistration cancelReg = cancellationToken.Register(() =>
        {
            try
            {
                cmd.Cancel();
            }
            catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
            {
            }
        });

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false);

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
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (rows.Count >= maxRows)
                {
                    wasTruncated = true;
                    break;
                }

                string?[] row = new string?[reader.FieldCount];
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    row[i] = SqliteValueFormatter.FormatCell(reader, i);
                }

                rows.Add(row);
            }
        }

        // Upgrade IsJson metadata if column values look like JSON objects/arrays.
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
        await reader.CloseAsync().ConfigureAwait(false);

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

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    internal static async Task<StreamedQuerySummary> ExecuteStreamingOnConnectionAsync(
        SqliteConnection connection,
        string sql,
        QueryExecutionOptions options,
        Action<IReadOnlyList<ColumnMetadata>> onColumns,
        Action<string?[]> onRow,
        CancellationToken cancellationToken)
    {
        Stopwatch sw = Stopwatch.StartNew();

        await using SqliteCommand cmd = new(sql, connection)
        {
            CommandTimeout = options.CommandTimeoutSeconds >= 0 ? options.CommandTimeoutSeconds : 30,
        };

        using CancellationTokenRegistration cancelReg = cancellationToken.Register(() =>
        {
            try
            {
                cmd.Cancel();
            }
            catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
            {
            }
        });

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false);

        List<ColumnMetadata> columns = new(reader.FieldCount);
        for (int i = 0; i < reader.FieldCount; i++)
        {
            columns.Add(SqliteValueFormatter.ReadColumnMetadata(reader, i));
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
                    break;
                }

                string?[] row = new string?[reader.FieldCount];
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    row[i] = SqliteValueFormatter.FormatCell(reader, i);
                }

                onRow(row);
                rowCount++;
            }
        }

        await reader.CloseAsync().ConfigureAwait(false);
        sw.Stop();
        return new StreamedQuerySummary(columns, rowCount, sw.ElapsedMilliseconds);
    }
}
