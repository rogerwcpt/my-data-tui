using System.Globalization;
using Microsoft.Data.Sqlite;
using MyDb.Core.Models;

namespace MyDb.Sqlite;

public static class SqliteValueFormatter
{
    public static ColumnMetadata ReadColumnMetadata(SqliteDataReader reader, int ordinal)
    {
        string name = reader.GetName(ordinal);
        string dataType = reader.GetDataTypeName(ordinal);
        if (string.IsNullOrWhiteSpace(dataType))
        {
            dataType = "TEXT";
        }

        string lower = dataType.ToLowerInvariant();
        bool isJson = lower.Contains("json", StringComparison.Ordinal);
        bool isNumeric = lower.Contains("int", StringComparison.Ordinal) ||
                         lower.Contains("real", StringComparison.Ordinal) ||
                         lower.Contains("floa", StringComparison.Ordinal) ||
                         lower.Contains("doub", StringComparison.Ordinal) ||
                         lower.Contains("num", StringComparison.Ordinal) ||
                         lower.Contains("dec", StringComparison.Ordinal);

        return new ColumnMetadata(name, dataType, IsJson: isJson, IsNumeric: isNumeric);
    }

    public static string? FormatCell(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        object value = reader.GetValue(ordinal);
        return value switch
        {
            string s => s,
            long l => l.ToString(CultureInfo.InvariantCulture),
            int i => i.ToString(CultureInfo.InvariantCulture),
            double d => d.ToString(CultureInfo.InvariantCulture),
            float f => f.ToString(CultureInfo.InvariantCulture),
            decimal m => m.ToString(CultureInfo.InvariantCulture),
            bool b => b ? "true" : "false",
            byte[] bytes => bytes.Length <= 64
                ? "0x" + Convert.ToHexString(bytes).ToLowerInvariant()
                : $"0x{Convert.ToHexString(bytes.AsSpan(0, 32)).ToLowerInvariant()}… ({bytes.Length} bytes)",
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString(),
        };
    }

    public static bool LooksLikeJsonObjectOrArray(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        ReadOnlySpan<char> trimmed = value.AsSpan().Trim();
        return (trimmed.Length >= 2 && trimmed[0] == '{' && trimmed[^1] == '}') ||
               (trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']');
    }
}
