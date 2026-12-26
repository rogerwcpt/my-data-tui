using System.Text.Json.Serialization;

namespace MyDb.Schema;

[JsonConverter(typeof(JsonStringEnumConverter<RelationKind>))]
public enum RelationKind
{
    Table,
    View,
    MaterializedView,
    ForeignTable,
}

public sealed record ColumnInfo(
    string Name,
    string DataType,
    bool IsNullable,
    bool IsPrimaryKey,
    string? DefaultExpression = null,
    int Ordinal = 0);

public sealed record IndexInfo(
    string Name,
    IReadOnlyList<string> Columns,
    bool IsUnique,
    bool IsPrimary);

public sealed record ForeignKeyInfo(
    string Name,
    string FromSchema,
    string FromTable,
    IReadOnlyList<string> FromColumns,
    string ToSchema,
    string ToTable,
    IReadOnlyList<string> ToColumns)
{
    [JsonIgnore]
    public string FromFullName => $"{FromSchema}.{FromTable}";

    [JsonIgnore]
    public string ToFullName => $"{ToSchema}.{ToTable}";
}

public sealed record TableInfo(
    string Schema,
    string Name,
    RelationKind Kind,
    IReadOnlyList<ColumnInfo> Columns,
    IReadOnlyList<IndexInfo> Indexes)
{
    [JsonIgnore]
    public string FullName => $"{Schema}.{Name}";

    public ColumnInfo? FindColumn(string columnName)
    {
        foreach (ColumnInfo col in Columns)
        {
            if (col.Name.Equals(columnName, StringComparison.OrdinalIgnoreCase))
            {
                return col;
            }
        }

        return null;
    }
}
