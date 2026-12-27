using System.Text.Json.Serialization;

namespace MyDb.Schema;

[JsonConverter(typeof(JsonStringEnumConverter<RelationKind>))]
public enum RelationKind
{
    Table,
    PartitionedTable,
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
    int Ordinal = 0,
    IReadOnlyList<string>? JsonPaths = null);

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

public sealed record FunctionInfo(
    string Schema,
    string Name,
    string Arguments,
    string ReturnType,
    string Language,
    bool IsProcedure = false)
{
    [JsonIgnore]
    public string FullName => $"{Schema}.{Name}";
}

public sealed record EnumTypeInfo(
    string Schema,
    string Name,
    IReadOnlyList<string> Labels)
{
    [JsonIgnore]
    public string FullName => $"{Schema}.{Name}";
}

public sealed record SequenceInfo(
    string Schema,
    string Name,
    string DataType)
{
    [JsonIgnore]
    public string FullName => $"{Schema}.{Name}";
}

public sealed record TriggerInfo(
    string Schema,
    string TableName,
    string Name,
    string Timing,
    string Events,
    string FunctionName)
{
    [JsonIgnore]
    public string TableFullName => $"{Schema}.{TableName}";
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
