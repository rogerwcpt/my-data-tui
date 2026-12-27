using System.Diagnostics;
using MyDb.Core.Models;
using MyDb.Core.Providers;
using MyDb.Core.Safety;

namespace MyDb.Core.Export;

public sealed record FullExportOutcome(
    string FilePath,
    OutputFormat Format,
    long RowsExported,
    long ElapsedMs,
    bool ExportedFullResultSet,
    string? Warning = null);

/// <summary>
/// Exports query results (CSV, XLSX, JSON, JSONL, Markdown, Table) — either the currently loaded rows
/// or the entire database result set streamed directly from an <see cref="ITabSession"/> in O(1) memory.
/// </summary>
public static class FullResultExporter
{
    private const int ProgressBatchSize = 500;

    public static async Task<FullExportOutcome> ExportFromTabSessionAsync(
        ITabSession? session,
        QueryResult currentResult,
        string? lastExecutedSql,
        OutputFormat format,
        string filePath,
        bool exportFullResultSet,
        int commandTimeoutSeconds = 30,
        Action<long>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(currentResult);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (currentResult.Columns.Count == 0)
        {
            throw new InvalidOperationException("No query results to export.");
        }

        Stopwatch sw = Stopwatch.StartNew();

        // Case 1: Loaded rows already contain the complete result set, or user opted for loaded rows only.
        if (!exportFullResultSet || !currentResult.WasTruncated || session is null)
        {
            long count = WriteBufferedRows(currentResult, format, filePath, onProgress, cancellationToken);
            sw.Stop();
            return new FullExportOutcome(
                FilePath: filePath,
                Format: format,
                RowsExported: count,
                ElapsedMs: sw.ElapsedMilliseconds,
                ExportedFullResultSet: !currentResult.WasTruncated);
        }

        // Case 2: Parked reader is still open on the session — write already-fetched rows, then stream
        // the remaining rows directly from the server without re-running the query.
        if (session.HasMoreRows)
        {
            try
            {
                long totalRows;
                using (ResultStreamWriter writer = ResultStreamWriter.CreateFile(filePath, format, currentResult.Columns))
                {
                    foreach (string?[] row in currentResult.Rows)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        writer.WriteRow(row);
                    }

                    onProgress?.Invoke(writer.RowsWritten);

                    await session.DrainRemainingRowsAsync(
                        row =>
                        {
                            writer.WriteRow(row);
                            if (onProgress is not null && writer.RowsWritten % ProgressBatchSize == 0)
                            {
                                onProgress(writer.RowsWritten);
                            }
                        },
                        cancellationToken).ConfigureAwait(false);

                    writer.Complete();
                    totalRows = writer.RowsWritten;
                }

                onProgress?.Invoke(totalRows);
                sw.Stop();
                return new FullExportOutcome(
                    FilePath: filePath,
                    Format: format,
                    RowsExported: totalRows,
                    ElapsedMs: sw.ElapsedMilliseconds,
                    ExportedFullResultSet: true);
            }
            catch
            {
                TryDeletePartialFile(filePath);
                throw;
            }
        }

        // Case 3: Result was truncated and the parked reader was already consumed (e.g. second export
        // to another format like XLSX after CSV). Re-run read-only SQL on the tab session with unlimited rows.
        if (!string.IsNullOrWhiteSpace(lastExecutedSql))
        {
            SqlSafetyAssessment safety = SqlSafetyClassifier.Classify(lastExecutedSql);
            if (!safety.IsWrite)
            {
                ResultStreamWriter? writer = null;
                try
                {
                    QueryExecutionOptions unlimitedOptions = new(
                        MaxRows: 0,
                        CommandTimeoutSeconds: commandTimeoutSeconds,
                        ReadOnly: session.Profile.ReadOnly);

                    await session.ExecuteStreamingAsync(
                        lastExecutedSql,
                        unlimitedOptions,
                        onColumns: cols =>
                        {
                            IReadOnlyList<ColumnMetadata> effectiveCols = cols.Count > 0 ? cols : currentResult.Columns;
                            writer = ResultStreamWriter.CreateFile(filePath, format, effectiveCols);
                        },
                        onRow: row =>
                        {
                            writer ??= ResultStreamWriter.CreateFile(filePath, format, currentResult.Columns);
                            writer.WriteRow(row);
                            if (onProgress is not null && writer.RowsWritten % ProgressBatchSize == 0)
                            {
                                onProgress(writer.RowsWritten);
                            }
                        },
                        cancellationToken).ConfigureAwait(false);

                    writer ??= ResultStreamWriter.CreateFile(filePath, format, currentResult.Columns);
                    writer.Complete();
                    long totalRows = writer.RowsWritten;
                    writer.Dispose();
                    writer = null;

                    onProgress?.Invoke(totalRows);
                    sw.Stop();
                    return new FullExportOutcome(
                        FilePath: filePath,
                        Format: format,
                        RowsExported: totalRows,
                        ElapsedMs: sw.ElapsedMilliseconds,
                        ExportedFullResultSet: true);
                }
                catch
                {
                    writer?.Dispose();
                    TryDeletePartialFile(filePath);
                    throw;
                }
            }

            // Never silently re-execute a write/DML query (e.g. INSERT ... RETURNING *).
            long fallbackCount = WriteBufferedRows(currentResult, format, filePath, onProgress, cancellationToken);
            sw.Stop();
            return new FullExportOutcome(
                FilePath: filePath,
                Format: format,
                RowsExported: fallbackCount,
                ElapsedMs: sw.ElapsedMilliseconds,
                ExportedFullResultSet: false,
                Warning: "Cursor already closed for write statement; exported loaded rows only to avoid re-executing write.");
        }

        long loadedCount = WriteBufferedRows(currentResult, format, filePath, onProgress, cancellationToken);
        sw.Stop();
        return new FullExportOutcome(
            FilePath: filePath,
            Format: format,
            RowsExported: loadedCount,
            ElapsedMs: sw.ElapsedMilliseconds,
            ExportedFullResultSet: false,
            Warning: "Original SQL unavailable; exported loaded rows only.");
    }

    private static long WriteBufferedRows(
        QueryResult result,
        OutputFormat format,
        string filePath,
        Action<long>? onProgress,
        CancellationToken cancellationToken)
    {
        try
        {
            long rowsWritten;
            using (ResultStreamWriter writer = ResultStreamWriter.CreateFile(filePath, format, result.Columns))
            {
                foreach (string?[] row in result.Rows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteRow(row);
                    if (onProgress is not null && writer.RowsWritten % ProgressBatchSize == 0)
                    {
                        onProgress(writer.RowsWritten);
                    }
                }

                writer.Complete();
                rowsWritten = writer.RowsWritten;
            }

            onProgress?.Invoke(rowsWritten);
            return rowsWritten;
        }
        catch
        {
            TryDeletePartialFile(filePath);
            throw;
        }
    }

    private static void TryDeletePartialFile(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
