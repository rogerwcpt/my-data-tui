using System.Text.Json.Serialization;

namespace MyDb.Schema;

/// <summary>
/// Immutable, lock-free snapshot of database metadata with O(1) table and FK adjacency lookups.
/// </summary>
public sealed class SchemaSnapshot
{
    private static readonly IReadOnlyList<TableInfo> EmptyTables = [];
    private static readonly IReadOnlyList<ForeignKeyInfo> EmptyForeignKeys = [];

    private readonly Dictionary<string, TableInfo> _tablesByFullName;
    private readonly Dictionary<string, List<TableInfo>> _tablesByShortName;
    private readonly Dictionary<string, List<TableInfo>> _tablesBySchema;
    private readonly Dictionary<string, List<ForeignKeyInfo>> _outboundFks;
    private readonly Dictionary<string, List<ForeignKeyInfo>> _inboundFks;
    private readonly HashSet<string> _schemaSet;

    public SchemaSnapshot(
        string databaseName,
        DateTimeOffset capturedAt,
        IReadOnlyList<string> schemas,
        IReadOnlyList<TableInfo> tables,
        IReadOnlyList<ForeignKeyInfo> foreignKeys)
    {
        DatabaseName = databaseName;
        CapturedAt = capturedAt;
        Schemas = schemas;
        Tables = tables;
        ForeignKeys = foreignKeys;

        _schemaSet = new HashSet<string>(schemas, StringComparer.OrdinalIgnoreCase);
        _tablesByFullName = new Dictionary<string, TableInfo>(tables.Count, StringComparer.OrdinalIgnoreCase);
        _tablesByShortName = new Dictionary<string, List<TableInfo>>(tables.Count, StringComparer.OrdinalIgnoreCase);
        _tablesBySchema = new Dictionary<string, List<TableInfo>>(schemas.Count, StringComparer.OrdinalIgnoreCase);
        _outboundFks = new Dictionary<string, List<ForeignKeyInfo>>(StringComparer.OrdinalIgnoreCase);
        _inboundFks = new Dictionary<string, List<ForeignKeyInfo>>(StringComparer.OrdinalIgnoreCase);

        foreach (string schema in schemas)
        {
            _tablesBySchema.TryAdd(schema, []);
        }

        foreach (TableInfo table in tables)
        {
            _schemaSet.Add(table.Schema);
            _tablesByFullName[table.FullName] = table;

            if (!_tablesByShortName.TryGetValue(table.Name, out List<TableInfo>? byName))
            {
                byName = [];
                _tablesByShortName[table.Name] = byName;
            }

            byName.Add(table);

            if (!_tablesBySchema.TryGetValue(table.Schema, out List<TableInfo>? bySchema))
            {
                bySchema = [];
                _tablesBySchema[table.Schema] = bySchema;
            }

            bySchema.Add(table);
        }

        // Prioritize 'public' schema when resolving unqualified table names.
        foreach (List<TableInfo> list in _tablesByShortName.Values)
        {
            if (list.Count > 1)
            {
                list.Sort(static (a, b) =>
                {
                    bool aPub = a.Schema.Equals("public", StringComparison.OrdinalIgnoreCase);
                    bool bPub = b.Schema.Equals("public", StringComparison.OrdinalIgnoreCase);
                    if (aPub != bPub)
                    {
                        return aPub ? -1 : 1;
                    }

                    return string.Compare(a.Schema, b.Schema, StringComparison.OrdinalIgnoreCase);
                });
            }
        }

        foreach (ForeignKeyInfo fk in foreignKeys)
        {
            if (!_outboundFks.TryGetValue(fk.FromFullName, out List<ForeignKeyInfo>? outList))
            {
                outList = [];
                _outboundFks[fk.FromFullName] = outList;
            }

            outList.Add(fk);

            if (!_inboundFks.TryGetValue(fk.ToFullName, out List<ForeignKeyInfo>? inList))
            {
                inList = [];
                _inboundFks[fk.ToFullName] = inList;
            }

            inList.Add(fk);
        }
    }

    public static SchemaSnapshot Empty { get; } = new("unknown", DateTimeOffset.MinValue, [], [], []);

    public string DatabaseName { get; }
    public DateTimeOffset CapturedAt { get; }
    public IReadOnlyList<string> Schemas { get; }
    public IReadOnlyList<TableInfo> Tables { get; }
    public IReadOnlyList<ForeignKeyInfo> ForeignKeys { get; }

    public bool HasSchema(string schemaName) => _schemaSet.Contains(schemaName);

    public TableInfo? FindTable(string? schema, string tableName)
    {
        if (!string.IsNullOrWhiteSpace(schema))
        {
            return _tablesByFullName.GetValueOrDefault($"{schema}.{tableName}");
        }

        return _tablesByShortName.TryGetValue(tableName, out List<TableInfo>? matches) && matches.Count > 0
            ? matches[0]
            : null;
    }

    public TableInfo? FindTableByQualifiedOrUnqualified(string name)
    {
        int dot = name.IndexOf('.', StringComparison.Ordinal);
        if (dot > 0 && dot < name.Length - 1)
        {
            return FindTable(name[..dot], name[(dot + 1)..]);
        }

        return FindTable(null, name);
    }

    public IReadOnlyList<TableInfo> GetTablesInSchema(string schema)
        => _tablesBySchema.TryGetValue(schema, out List<TableInfo>? list) ? list : EmptyTables;

    public IReadOnlyList<ForeignKeyInfo> GetOutboundForeignKeys(TableInfo table)
        => _outboundFks.TryGetValue(table.FullName, out List<ForeignKeyInfo>? list) ? list : EmptyForeignKeys;

    public IReadOnlyList<ForeignKeyInfo> GetInboundForeignKeys(TableInfo table)
        => _inboundFks.TryGetValue(table.FullName, out List<ForeignKeyInfo>? list) ? list : EmptyForeignKeys;

    public bool IsForeignKeyColumn(TableInfo table, string columnName)
    {
        foreach (ForeignKeyInfo fk in GetOutboundForeignKeys(table))
        {
            foreach (string col in fk.FromColumns)
            {
                if (col.Equals(columnName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SchemaSnapshot))]
[JsonSerializable(typeof(TableInfo))]
[JsonSerializable(typeof(IReadOnlyList<TableInfo>))]
[JsonSerializable(typeof(ColumnInfo))]
[JsonSerializable(typeof(ForeignKeyInfo))]
[JsonSerializable(typeof(IndexInfo))]
public partial class SchemaJsonContext : JsonSerializerContext;
