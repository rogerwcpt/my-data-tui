using System.Text.Json.Serialization;

namespace MyDb.Schema;

/// <summary>
/// Immutable, lock-free snapshot of database metadata with O(1) table, FK adjacency,
/// function, enum, sequence, and trigger lookups.
/// </summary>
public sealed class SchemaSnapshot
{
    private static readonly IReadOnlyList<TableInfo> EmptyTables = [];
    private static readonly IReadOnlyList<ForeignKeyInfo> EmptyForeignKeys = [];
    private static readonly IReadOnlyList<FunctionInfo> EmptyFunctions = [];
    private static readonly IReadOnlyList<EnumTypeInfo> EmptyEnums = [];
    private static readonly IReadOnlyList<SequenceInfo> EmptySequences = [];
    private static readonly IReadOnlyList<TriggerInfo> EmptyTriggers = [];

    private readonly Dictionary<string, TableInfo> _tablesByFullName;
    private readonly Dictionary<string, List<TableInfo>> _tablesByShortName;
    private readonly Dictionary<string, List<TableInfo>> _tablesBySchema;
    private readonly Dictionary<string, List<ForeignKeyInfo>> _outboundFks;
    private readonly Dictionary<string, List<ForeignKeyInfo>> _inboundFks;
    private readonly Dictionary<string, List<FunctionInfo>> _functionsBySchema;
    private readonly Dictionary<string, List<EnumTypeInfo>> _enumsBySchema;
    private readonly Dictionary<string, List<SequenceInfo>> _sequencesBySchema;
    private readonly Dictionary<string, List<TriggerInfo>> _triggersByTable;
    private readonly HashSet<string> _schemaSet;

    public SchemaSnapshot(
        string databaseName,
        DateTimeOffset capturedAt,
        IReadOnlyList<string> schemas,
        IReadOnlyList<TableInfo> tables,
        IReadOnlyList<ForeignKeyInfo> foreignKeys,
        IReadOnlyList<FunctionInfo>? functions = null,
        IReadOnlyList<EnumTypeInfo>? enums = null,
        IReadOnlyList<SequenceInfo>? sequences = null,
        IReadOnlyList<TriggerInfo>? triggers = null)
    {
        DatabaseName = databaseName;
        CapturedAt = capturedAt;
        Schemas = schemas;
        Tables = tables;
        ForeignKeys = foreignKeys;
        Functions = functions ?? EmptyFunctions;
        Enums = enums ?? EmptyEnums;
        Sequences = sequences ?? EmptySequences;
        Triggers = triggers ?? EmptyTriggers;

        _schemaSet = new HashSet<string>(schemas, StringComparer.OrdinalIgnoreCase);
        _tablesByFullName = new Dictionary<string, TableInfo>(tables.Count, StringComparer.OrdinalIgnoreCase);
        _tablesByShortName = new Dictionary<string, List<TableInfo>>(tables.Count, StringComparer.OrdinalIgnoreCase);
        _tablesBySchema = new Dictionary<string, List<TableInfo>>(schemas.Count, StringComparer.OrdinalIgnoreCase);
        _outboundFks = new Dictionary<string, List<ForeignKeyInfo>>(StringComparer.OrdinalIgnoreCase);
        _inboundFks = new Dictionary<string, List<ForeignKeyInfo>>(StringComparer.OrdinalIgnoreCase);
        _functionsBySchema = new Dictionary<string, List<FunctionInfo>>(StringComparer.OrdinalIgnoreCase);
        _enumsBySchema = new Dictionary<string, List<EnumTypeInfo>>(StringComparer.OrdinalIgnoreCase);
        _sequencesBySchema = new Dictionary<string, List<SequenceInfo>>(StringComparer.OrdinalIgnoreCase);
        _triggersByTable = new Dictionary<string, List<TriggerInfo>>(StringComparer.OrdinalIgnoreCase);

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

        // Prioritize default schemas ('public' for PostgreSQL, 'main' for SQLite) when resolving unqualified table names.
        foreach (List<TableInfo> list in _tablesByShortName.Values)
        {
            if (list.Count > 1)
            {
                list.Sort(static (a, b) =>
                {
                    bool aDefault = IsDefaultSchema(a.Schema);
                    bool bDefault = IsDefaultSchema(b.Schema);
                    if (aDefault != bDefault)
                    {
                        return aDefault ? -1 : 1;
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

        foreach (FunctionInfo fn in Functions)
        {
            if (!_functionsBySchema.TryGetValue(fn.Schema, out List<FunctionInfo>? list))
            {
                list = [];
                _functionsBySchema[fn.Schema] = list;
            }

            list.Add(fn);
        }

        foreach (EnumTypeInfo en in Enums)
        {
            if (!_enumsBySchema.TryGetValue(en.Schema, out List<EnumTypeInfo>? list))
            {
                list = [];
                _enumsBySchema[en.Schema] = list;
            }

            list.Add(en);
        }

        foreach (SequenceInfo seq in Sequences)
        {
            if (!_sequencesBySchema.TryGetValue(seq.Schema, out List<SequenceInfo>? list))
            {
                list = [];
                _sequencesBySchema[seq.Schema] = list;
            }

            list.Add(seq);
        }

        foreach (TriggerInfo trig in Triggers)
        {
            if (!_triggersByTable.TryGetValue(trig.TableFullName, out List<TriggerInfo>? list))
            {
                list = [];
                _triggersByTable[trig.TableFullName] = list;
            }

            list.Add(trig);
        }
    }

    public static SchemaSnapshot Empty { get; } = new("unknown", DateTimeOffset.MinValue, [], [], []);

    public string DatabaseName { get; }
    public DateTimeOffset CapturedAt { get; }
    public IReadOnlyList<string> Schemas { get; }
    public IReadOnlyList<TableInfo> Tables { get; }
    public IReadOnlyList<ForeignKeyInfo> ForeignKeys { get; }
    public IReadOnlyList<FunctionInfo> Functions { get; }
    public IReadOnlyList<EnumTypeInfo> Enums { get; }
    public IReadOnlyList<SequenceInfo> Sequences { get; }
    public IReadOnlyList<TriggerInfo> Triggers { get; }

    public static bool IsDefaultSchema(string schema)
        => schema.Equals("public", StringComparison.OrdinalIgnoreCase) ||
           schema.Equals("main", StringComparison.OrdinalIgnoreCase);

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

    public IReadOnlyList<FunctionInfo> GetFunctionsInSchema(string schema)
        => _functionsBySchema.TryGetValue(schema, out List<FunctionInfo>? list) ? list : EmptyFunctions;

    public IReadOnlyList<EnumTypeInfo> GetEnumsInSchema(string schema)
        => _enumsBySchema.TryGetValue(schema, out List<EnumTypeInfo>? list) ? list : EmptyEnums;

    public IReadOnlyList<SequenceInfo> GetSequencesInSchema(string schema)
        => _sequencesBySchema.TryGetValue(schema, out List<SequenceInfo>? list) ? list : EmptySequences;

    public IReadOnlyList<TriggerInfo> GetTriggersForTable(TableInfo table)
        => _triggersByTable.TryGetValue(table.FullName, out List<TriggerInfo>? list) ? list : EmptyTriggers;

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
[JsonSerializable(typeof(FunctionInfo))]
[JsonSerializable(typeof(EnumTypeInfo))]
[JsonSerializable(typeof(SequenceInfo))]
[JsonSerializable(typeof(TriggerInfo))]
public partial class SchemaJsonContext : JsonSerializerContext;
