using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MyDb.Core.Models;

namespace MyDb.Core.Export;

/// <summary>
/// Formats individual grid cells and rows for clipboard operations:
/// raw cell, single-row CSV, single-row JSON, and PostgreSQL INSERT statements.
/// </summary>
public static partial class ResultClipboardFormatter
{
    [GeneratedRegex(@"\bFROM\s+((?:""[^""]+""|[a-zA-Z_][a-zA-Z0-9_$]*)(?:\s*\.\s*(?:""[^""]+""|[a-zA-Z_][a-zA-Z0-9_$]*))?)", RegexOptions.IgnoreCase)]
    private static partial Regex FromTableRegex();

    public static string FormatCell(IReadOnlyList<ColumnMetadata> columns, string?[] row, int col)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(row);

        if (col < 0 || col >= columns.Count || col >= row.Length)
        {
            return string.Empty;
        }

        return row[col] ?? ResultExporter.NullDisplay;
    }

    public static string FormatRowAsCsv(IReadOnlyList<ColumnMetadata> columns, string?[] row)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(row);

        QueryResult single = new()
        {
            Columns = columns,
            Rows = [row],
        };

        string csv = ResultExporter.FormatToString(single, OutputFormat.Csv);
        string[] lines = csv.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        return lines.Length >= 2 ? lines[1] : csv.TrimEnd();
    }

    public static string FormatRowAsJson(IReadOnlyList<ColumnMetadata> columns, string?[] row, bool indented = true)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(row);

        using MemoryStream ms = new();
        using (Utf8JsonWriter jw = new(ms, new JsonWriterOptions { Indented = indented }))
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

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static string FormatRowAsInsert(
        IReadOnlyList<ColumnMetadata> columns,
        string?[] row,
        string tableName)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(row);

        string safeTable = string.IsNullOrWhiteSpace(tableName) ? "table_name" : FormatQualifiedIdentifier(tableName.Trim());
        string colList = string.Join(", ", columns.Select(c => QuoteIdentifierIfNeeded(c.Name)));

        string[] values = new string[columns.Count];
        for (int c = 0; c < columns.Count; c++)
        {
            string? val = c < row.Length ? row[c] : null;
            values[c] = FormatSqlLiteral(val, columns[c]);
        }

        return $"INSERT INTO {safeTable} ({colList}) VALUES ({string.Join(", ", values)});";
    }

    public static string InferTargetTableName(string? sql, string fallback = "table_name")
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return fallback;
        }

        Match match = FromTableRegex().Match(sql);
        if (!match.Success)
        {
            return fallback;
        }

        return match.Groups[1].Value.Replace(" ", string.Empty, StringComparison.Ordinal);
    }

    private static string FormatSqlLiteral(string? value, ColumnMetadata column)
    {
        if (value is null)
        {
            return "NULL";
        }

        if (column.IsNumeric &&
            decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out _))
        {
            return value;
        }

        if (column.DataTypeName.Equals("bool", StringComparison.OrdinalIgnoreCase) ||
            column.DataTypeName.Equals("boolean", StringComparison.OrdinalIgnoreCase))
        {
            if (value.Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                return "TRUE";
            }

            if (value.Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                return "FALSE";
            }
        }

        string escaped = value.Replace("'", "''", StringComparison.Ordinal);
        if (column.IsJson)
        {
            string castType = column.DataTypeName.Equals("jsonb", StringComparison.OrdinalIgnoreCase) ? "jsonb" : "json";
            return $"'{escaped}'::{castType}";
        }

        return $"'{escaped}'";
    }

    private static string FormatQualifiedIdentifier(string name)
    {
        string[] parts = name.Split('.', StringSplitOptions.RemoveEmptyEntries);
        return string.Join(".", parts.Select(p => QuoteIdentifierIfNeeded(p.Trim('"'))));
    }

    private static string QuoteIdentifierIfNeeded(string identifier)
    {
        bool simple = identifier.Length > 0 &&
                      (char.IsLower(identifier[0]) || identifier[0] == '_') &&
                      identifier.All(ch => char.IsLower(ch) || char.IsDigit(ch) || ch == '_');

        if (simple)
        {
            return identifier;
        }

        return $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }
}
