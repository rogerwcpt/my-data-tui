using System.Text;
using System.Text.Json;
using MyDb.Core.Models;

namespace MyDb.Core.Export;

public static class ResultExporter
{
    public const string NullDisplay = "NULL";

    public static void Write(QueryResult result, OutputFormat format, TextWriter writer)
    {
        switch (format)
        {
            case OutputFormat.Table:
                WriteTable(result, writer);
                break;
            case OutputFormat.Json:
                WriteJson(result, writer);
                break;
            case OutputFormat.Jsonl:
                WriteJsonl(result, writer);
                break;
            case OutputFormat.Csv:
                WriteCsv(result, writer);
                break;
            case OutputFormat.Markdown:
                WriteMarkdown(result, writer);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported output format.");
        }
    }

    public static string FormatToString(QueryResult result, OutputFormat format)
    {
        using StringWriter sw = new();
        Write(result, format, sw);
        return sw.ToString();
    }

    private static void WriteTable(QueryResult result, TextWriter writer)
    {
        if (result.Columns.Count == 0)
        {
            if (result.RecordsAffected is int affected && affected >= 0)
            {
                writer.WriteLine($"OK ({affected} rows affected)");
            }
            else
            {
                writer.WriteLine("OK");
            }

            return;
        }

        int colCount = result.Columns.Count;
        int[] widths = new int[colCount];

        for (int c = 0; c < colCount; c++)
        {
            widths[c] = result.Columns[c].Name.Length;
        }

        List<string[]> displayRows = new(result.Rows.Count);
        foreach (string?[] row in result.Rows)
        {
            string[] display = new string[colCount];
            for (int c = 0; c < colCount; c++)
            {
                string cell = c < row.Length && row[c] is not null
                    ? FlattenSingleLine(row[c]!)
                    : NullDisplay;
                display[c] = cell;
                if (cell.Length > widths[c])
                {
                    widths[c] = Math.Min(cell.Length, 80);
                }
            }

            displayRows.Add(display);
        }

        // Header
        StringBuilder sb = new();
        for (int c = 0; c < colCount; c++)
        {
            if (c > 0)
            {
                sb.Append(" | ");
            }

            sb.Append(PadAndTruncate(result.Columns[c].Name, widths[c], alignRight: false));
        }

        writer.WriteLine(sb.ToString());

        // Separator
        sb.Clear();
        for (int c = 0; c < colCount; c++)
        {
            if (c > 0)
            {
                sb.Append("-+-");
            }

            sb.Append('-', widths[c]);
        }

        writer.WriteLine(sb.ToString());

        // Rows
        foreach (string[] row in displayRows)
        {
            sb.Clear();
            for (int c = 0; c < colCount; c++)
            {
                if (c > 0)
                {
                    sb.Append(" | ");
                }

                bool alignRight = result.Columns[c].IsNumeric && row[c] != NullDisplay;
                sb.Append(PadAndTruncate(row[c], widths[c], alignRight));
            }

            writer.WriteLine(sb.ToString());
        }
    }

    private static void WriteJson(QueryResult result, TextWriter writer)
    {
        using MemoryStream ms = new();
        using (Utf8JsonWriter jw = new(ms, new JsonWriterOptions { Indented = true }))
        {
            jw.WriteStartArray();
            foreach (string?[] row in result.Rows)
            {
                WriteJsonRowObject(jw, result.Columns, row);
            }

            jw.WriteEndArray();
        }

        writer.WriteLine(Encoding.UTF8.GetString(ms.ToArray()));
    }

    private static void WriteJsonl(QueryResult result, TextWriter writer)
    {
        foreach (string?[] row in result.Rows)
        {
            using MemoryStream ms = new();
            using (Utf8JsonWriter jw = new(ms, new JsonWriterOptions { Indented = false }))
            {
                WriteJsonRowObject(jw, result.Columns, row);
            }

            writer.WriteLine(Encoding.UTF8.GetString(ms.ToArray()));
        }
    }

    private static void WriteJsonRowObject(Utf8JsonWriter jw, IReadOnlyList<ColumnMetadata> columns, string?[] row)
    {
        jw.WriteStartObject();
        for (int c = 0; c < columns.Count; c++)
        {
            string colName = columns[c].Name;
            string? val = c < row.Length ? row[c] : null;
            if (val is null)
            {
                jw.WriteNull(colName);
            }
            else if (columns[c].IsJson)
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(val);
                    jw.WritePropertyName(colName);
                    doc.RootElement.WriteTo(jw);
                }
                catch (JsonException)
                {
                    jw.WriteString(colName, val);
                }
            }
            else
            {
                jw.WriteString(colName, val);
            }
        }

        jw.WriteEndObject();
    }

    private static void WriteCsv(QueryResult result, TextWriter writer)
    {
        if (result.Columns.Count == 0)
        {
            return;
        }

        writer.WriteLine(string.Join(",", result.Columns.Select(c => EscapeCsv(c.Name))));

        foreach (string?[] row in result.Rows)
        {
            string[] fields = new string[result.Columns.Count];
            for (int c = 0; c < result.Columns.Count; c++)
            {
                string? val = c < row.Length ? row[c] : null;
                fields[c] = val is null ? string.Empty : EscapeCsv(val);
            }

            writer.WriteLine(string.Join(",", fields));
        }
    }

    private static void WriteMarkdown(QueryResult result, TextWriter writer)
    {
        if (result.Columns.Count == 0)
        {
            return;
        }

        writer.Write("| ");
        writer.Write(string.Join(" | ", result.Columns.Select(c => EscapeMarkdown(c.Name))));
        writer.WriteLine(" |");

        writer.Write("| ");
        writer.Write(string.Join(" | ", result.Columns.Select(c => c.IsNumeric ? "---:" : "---")));
        writer.WriteLine(" |");

        foreach (string?[] row in result.Rows)
        {
            writer.Write("| ");
            string[] cells = new string[result.Columns.Count];
            for (int c = 0; c < result.Columns.Count; c++)
            {
                string? val = c < row.Length ? row[c] : null;
                cells[c] = val is null ? "_NULL_" : EscapeMarkdown(FlattenSingleLine(val));
            }

            writer.Write(string.Join(" | ", cells));
            writer.WriteLine(" |");
        }
    }

    private static string EscapeCsv(string value)
    {
        bool needsQuotes = value.IndexOfAny([',', '"', '\r', '\n']) >= 0;
        if (!needsQuotes)
        {
            return value;
        }

        return $"\"{value.Replace("\"", "\"\"")}\"";
    }

    private static string EscapeMarkdown(string value)
        => value.Replace("|", "\\|");

    private static string FlattenSingleLine(string value)
        => value.Replace("\r\n", "\\n").Replace("\n", "\\n").Replace("\r", "\\r");

    private static string PadAndTruncate(string text, int width, bool alignRight)
    {
        if (text.Length > width)
        {
            text = width > 1 ? text[..(width - 1)] + "…" : text[..width];
        }

        return alignRight ? text.PadLeft(width) : text.PadRight(width);
    }
}
