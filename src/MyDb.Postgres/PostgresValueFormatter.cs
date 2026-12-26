using System.Globalization;
using System.Text;
using MyDb.Core.Models;
using Npgsql;

namespace MyDb.Postgres;

public static class PostgresValueFormatter
{
    private static readonly HashSet<string> NumericTypeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "int2", "int4", "int8", "smallint", "integer", "bigint",
        "float4", "float8", "real", "double precision",
        "numeric", "decimal", "money", "oid",
    };

    public static ColumnMetadata ReadColumnMetadata(NpgsqlDataReader reader, int ordinal)
    {
        string name = reader.GetName(ordinal);
        string dataType = reader.GetDataTypeName(ordinal);
        bool isJson = dataType.Equals("json", StringComparison.OrdinalIgnoreCase) ||
                      dataType.Equals("jsonb", StringComparison.OrdinalIgnoreCase);
        bool isNumeric = NumericTypeNames.Contains(dataType);
        return new ColumnMetadata(name, dataType, isJson, isNumeric);
    }

    public static string? FormatCell(NpgsqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        object value = reader.GetValue(ordinal);
        return FormatValue(value);
    }

    public static string? FormatValue(object? value)
    {
        return value switch
        {
            null or DBNull => null,
            string s => s,
            bool b => b ? "true" : "false",
            byte[] bytes => "\\x" + Convert.ToHexStringLower(bytes),
            DateTimeOffset dto => dto.ToString("O", CultureInfo.InvariantCulture),
            DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss.FFFFFF", CultureInfo.InvariantCulture),
            DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            TimeOnly t => t.ToString("HH:mm:ss.FFFFFF", CultureInfo.InvariantCulture),
            Array arr => FormatArray(arr),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString(),
        };
    }

    private static string FormatArray(Array array)
    {
        StringBuilder sb = new();
        sb.Append('{');
        for (int i = 0; i < array.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            object? item = array.GetValue(i);
            if (item is null || item is DBNull)
            {
                sb.Append("NULL");
            }
            else
            {
                string? formatted = FormatValue(item);
                if (formatted is null)
                {
                    sb.Append("NULL");
                }
                else if (formatted.IndexOfAny([',', '{', '}', '"', ' ']) >= 0 || formatted.Length == 0)
                {
                    sb.Append('"');
                    sb.Append(formatted.Replace("\\", "\\\\").Replace("\"", "\\\""));
                    sb.Append('"');
                }
                else
                {
                    sb.Append(formatted);
                }
            }
        }

        sb.Append('}');
        return sb.ToString();
    }
}
