using System.Text;
using System.Text.Json;
using MyDb.Core.Models;

namespace MyDb.Core.Export;

/// <summary>
/// Unified streaming result writer supporting CSV, XLSX, JSON, JSONL, Markdown, and Table output.
/// Streams CSV, XLSX, JSON, JSONL, and Markdown row-by-row in O(1) memory so full database exports
/// scale to arbitrarily large result sets without buffering all rows in RAM.
/// </summary>
public sealed class ResultStreamWriter : IDisposable
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly Stream _outputStream;
    private readonly OutputFormat _format;
    private readonly IReadOnlyList<ColumnMetadata> _columns;
    private readonly bool _leaveOpen;

    private readonly StreamWriter? _textWriter;
    private readonly Utf8JsonWriter? _jsonWriter;
    private readonly XlsxWorkbookWriter? _xlsxWriter;
    private readonly List<string?[]>? _tableBuffer;

    private bool _completed;
    private bool _disposed;

    private ResultStreamWriter(
        Stream outputStream,
        OutputFormat format,
        IReadOnlyList<ColumnMetadata> columns,
        bool leaveOpen)
    {
        _outputStream = outputStream;
        _format = format;
        _columns = columns;
        _leaveOpen = leaveOpen;

        switch (format)
        {
            case OutputFormat.Xlsx:
                _xlsxWriter = new XlsxWorkbookWriter(outputStream, columns, leaveOpen: leaveOpen);
                break;

            case OutputFormat.Json:
                _jsonWriter = new Utf8JsonWriter(outputStream, new JsonWriterOptions { Indented = true });
                _jsonWriter.WriteStartArray();
                break;

            case OutputFormat.Csv:
                _textWriter = new StreamWriter(outputStream, Utf8NoBom, bufferSize: 65_536, leaveOpen: leaveOpen);
                if (columns.Count > 0)
                {
                    _textWriter.WriteLine(string.Join(",", columns.Select(static c => ResultExporter.EscapeCsv(c.Name))));
                }

                break;

            case OutputFormat.Jsonl:
                _textWriter = new StreamWriter(outputStream, Utf8NoBom, bufferSize: 65_536, leaveOpen: leaveOpen);
                break;

            case OutputFormat.Markdown:
                _textWriter = new StreamWriter(outputStream, Utf8NoBom, bufferSize: 65_536, leaveOpen: leaveOpen);
                if (columns.Count > 0)
                {
                    _textWriter.Write("| ");
                    _textWriter.Write(string.Join(" | ", columns.Select(static c => ResultExporter.EscapeMarkdown(c.Name))));
                    _textWriter.WriteLine(" |");
                    _textWriter.Write("| ");
                    _textWriter.Write(string.Join(" | ", columns.Select(static c => c.IsNumeric ? "---:" : "---")));
                    _textWriter.WriteLine(" |");
                }

                break;

            case OutputFormat.Table:
                _textWriter = new StreamWriter(outputStream, Utf8NoBom, bufferSize: 65_536, leaveOpen: leaveOpen);
                _tableBuffer = [];
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported output format.");
        }
    }

    public long RowsWritten { get; private set; }

    public static ResultStreamWriter Create(
        Stream outputStream,
        OutputFormat format,
        IReadOnlyList<ColumnMetadata> columns,
        bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(outputStream);
        ArgumentNullException.ThrowIfNull(columns);
        return new ResultStreamWriter(outputStream, format, columns, leaveOpen);
    }

    public static ResultStreamWriter CreateFile(
        string filePath,
        OutputFormat format,
        IReadOnlyList<ColumnMetadata> columns)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(columns);

        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        FileStream fs = new(filePath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65_536);
        try
        {
            return new ResultStreamWriter(fs, format, columns, leaveOpen: false);
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    public void WriteRow(string?[] row)
    {
        ArgumentNullException.ThrowIfNull(row);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_completed)
        {
            throw new InvalidOperationException("Cannot write rows after Complete() has been called.");
        }

        switch (_format)
        {
            case OutputFormat.Xlsx:
                _xlsxWriter!.WriteRow(row);
                break;

            case OutputFormat.Csv:
                if (_columns.Count > 0)
                {
                    ResultExporter.WriteCsvRow(_columns, row, _textWriter!);
                }

                break;

            case OutputFormat.Json:
                ResultExporter.WriteJsonRowObject(_jsonWriter!, _columns, row);
                if (_jsonWriter!.BytesPending >= 65_536)
                {
                    _jsonWriter.Flush();
                }

                break;

            case OutputFormat.Jsonl:
                ResultExporter.WriteJsonlRow(_columns, row, _textWriter!);
                break;

            case OutputFormat.Markdown:
                if (_columns.Count > 0)
                {
                    ResultExporter.WriteMarkdownRow(_columns, row, _textWriter!);
                }

                break;

            case OutputFormat.Table:
                _tableBuffer!.Add(row);
                break;
        }

        RowsWritten++;
    }

    public void Complete()
    {
        if (_completed || _disposed)
        {
            return;
        }

        _completed = true;

        switch (_format)
        {
            case OutputFormat.Xlsx:
                _xlsxWriter!.Complete();
                break;

            case OutputFormat.Json:
                _jsonWriter!.WriteEndArray();
                _jsonWriter.Flush();
                byte[] newline = Utf8NoBom.GetBytes(Environment.NewLine);
                _outputStream.Write(newline, 0, newline.Length);
                _outputStream.Flush();
                break;

            case OutputFormat.Table:
                ResultExporter.Write(
                    new QueryResult { Columns = _columns, Rows = _tableBuffer! },
                    OutputFormat.Table,
                    _textWriter!);
                _textWriter!.Flush();
                break;

            default:
                _textWriter?.Flush();
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            if (!_completed)
            {
                Complete();
            }
        }
        finally
        {
            _disposed = true;
            _xlsxWriter?.Dispose();
            _jsonWriter?.Dispose();
            _textWriter?.Dispose();

            // When using Json (no StreamWriter/XlsxWorkbookWriter owns the stream), close stream unless leaveOpen.
            if (_format == OutputFormat.Json && !_leaveOpen)
            {
                _outputStream.Dispose();
            }
        }
    }
}
