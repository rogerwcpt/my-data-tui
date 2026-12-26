using System.Globalization;
using System.Text;
using System.Text.Json;
using MyDb.Core.Models;

namespace MyDb.Tui.State;

/// <summary>
/// Formats selected grid cells and full rows for the vertical Cell Inspector pane,
/// pretty-printing JSON/JSONB values and providing a vertical record breakdown for wide tables.
/// </summary>
public static class CellInspectorFormatter
{
    public static string FormatCellAndRecord(ResultTableSource source, int row, int col)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (source.Columns == 0 || source.Rows == 0 || row < 0 || row >= source.Rows)
        {
            return "No cell selected.\n\nRun a query (Ctrl+Enter) and select a cell to inspect JSON, long text, or vertical columns.";
        }

        int safeCol = Math.Clamp(col, 0, source.Columns - 1);
        ColumnMetadata column = source.Result.Columns[safeCol];
        string? rawValue = source.GetRawCell(row, safeCol);

        StringBuilder sb = new();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Column: {column.Name} ({column.DataTypeName})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Row {row + 1} of {source.Rows}");
        sb.AppendLine(new string('─', 36));

        if (rawValue is null)
        {
            sb.AppendLine("<NULL>");
        }
        else if (column.IsJson || LooksLikeJson(rawValue))
        {
            sb.AppendLine(TryPrettyPrintJson(rawValue));
        }
        else
        {
            sb.AppendLine(rawValue);
        }

        // Append vertical record view (pgcli \x style) for wide tables.
        string?[]? fullRow = source.GetRawRow(row);
        if (fullRow is not null && source.Columns > 1)
        {
            sb.AppendLine();
            sb.AppendLine("── Vertical Record ─────────────────");
            for (int c = 0; c < source.Columns; c++)
            {
                string colName = source.Result.Columns[c].Name;
                string? val = c < fullRow.Length ? fullRow[c] : null;
                string single = val is null
                    ? "<NULL>"
                    : val.Replace("\r\n", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
                if (single.Length > 140)
                {
                    single = single[..139] + "…";
                }

                sb.AppendLine(CultureInfo.InvariantCulture, $"{colName}: {single}");
            }
        }

        return sb.ToString();
    }

    public static string TryPrettyPrintJson(string raw)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(raw);
            using MemoryStream ms = new();
            using (Utf8JsonWriter writer = new(ms, new JsonWriterOptions { Indented = true }))
            {
                doc.RootElement.WriteTo(writer);
            }

            return Encoding.UTF8.GetString(ms.ToArray());
        }
        catch (JsonException)
        {
            return raw;
        }
    }

    private static bool LooksLikeJson(string value)
    {
        ReadOnlySpan<char> trimmed = value.AsSpan().Trim();
        return trimmed.Length >= 2 &&
               ((trimmed[0] == '{' && trimmed[^1] == '}') ||
                (trimmed[0] == '[' && trimmed[^1] == ']'));
    }
}
