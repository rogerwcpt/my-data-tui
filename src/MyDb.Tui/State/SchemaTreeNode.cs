using MyDb.Schema;
using Terminal.Gui.Views;

namespace MyDb.Tui.State;

public enum SchemaNodeKind
{
    Schema,
    Table,
    View,
    Column,
    IndexesFolder,
    Index,
    TriggersFolder,
    Trigger,
    FunctionsFolder,
    Function,
    EnumsFolder,
    EnumType,
    SequencesFolder,
    Sequence,
}

public sealed record SchemaTreeNode(
    SchemaNodeKind Kind,
    string DisplayText,
    string? SchemaName = null,
    TableInfo? Table = null,
    ColumnInfo? Column = null,
    IndexInfo? Index = null,
    FunctionInfo? Function = null,
    EnumTypeInfo? EnumType = null,
    SequenceInfo? Sequence = null,
    TriggerInfo? Trigger = null)
{
    public override string ToString() => DisplayText;
}

/// <summary>
/// TreeBuilder for Terminal.Gui TreeView&lt;SchemaTreeNode&gt; rendering schemas, tables, partitioned tables,
/// views, columns (PK/FK/type), indexes, triggers, functions/procedures, enums, and sequences
/// with live incremental substring filtering.
/// </summary>
public sealed class SchemaTreeBuilder : ITreeBuilder<SchemaTreeNode>
{
    private readonly SchemaSnapshot _snapshot;
    private readonly string _filter;

    public SchemaTreeBuilder(SchemaSnapshot snapshot, string? filter = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _snapshot = snapshot;
        _filter = filter?.Trim() ?? string.Empty;
    }

    public bool SupportsCanExpand => true;
    public bool HasActiveFilter => _filter.Length > 0;

    public IReadOnlyList<SchemaTreeNode> GetRootNodes()
    {
        List<SchemaTreeNode> roots = [];
        foreach (string schema in _snapshot.Schemas)
        {
            List<TableInfo> matchingTables = GetFilteredTables(schema);
            List<FunctionInfo> matchingFuncs = GetFilteredFunctions(schema);
            List<EnumTypeInfo> matchingEnums = GetFilteredEnums(schema);
            List<SequenceInfo> matchingSeqs = GetFilteredSequences(schema);
            int total = matchingTables.Count + matchingFuncs.Count + matchingEnums.Count + matchingSeqs.Count;

            if (HasActiveFilter && total == 0 && !Matches(schema))
            {
                continue;
            }

            roots.Add(new SchemaTreeNode(SchemaNodeKind.Schema, $"{schema} ({matchingTables.Count})", SchemaName: schema));
        }

        return roots;
    }

    public bool CanExpand(SchemaTreeNode toExpand)
    {
        return toExpand.Kind switch
        {
            SchemaNodeKind.Schema when toExpand.SchemaName is not null =>
                GetFilteredTables(toExpand.SchemaName).Count > 0 ||
                GetFilteredFunctions(toExpand.SchemaName).Count > 0 ||
                GetFilteredEnums(toExpand.SchemaName).Count > 0 ||
                GetFilteredSequences(toExpand.SchemaName).Count > 0,
            SchemaNodeKind.Table or SchemaNodeKind.View when toExpand.Table is not null =>
                GetFilteredColumns(toExpand.Table).Count > 0 ||
                toExpand.Table.Indexes.Count > 0 ||
                _snapshot.GetTriggersForTable(toExpand.Table).Count > 0,
            SchemaNodeKind.IndexesFolder => toExpand.Table is not null && toExpand.Table.Indexes.Count > 0,
            SchemaNodeKind.TriggersFolder => toExpand.Table is not null && _snapshot.GetTriggersForTable(toExpand.Table).Count > 0,
            SchemaNodeKind.FunctionsFolder => toExpand.SchemaName is not null && GetFilteredFunctions(toExpand.SchemaName).Count > 0,
            SchemaNodeKind.EnumsFolder => toExpand.SchemaName is not null && GetFilteredEnums(toExpand.SchemaName).Count > 0,
            SchemaNodeKind.SequencesFolder => toExpand.SchemaName is not null && GetFilteredSequences(toExpand.SchemaName).Count > 0,
            _ => false,
        };
    }

    public IEnumerable<SchemaTreeNode> GetChildren(SchemaTreeNode forObject)
    {
        switch (forObject.Kind)
        {
            case SchemaNodeKind.Schema when forObject.SchemaName is not null:
                foreach (TableInfo table in GetFilteredTables(forObject.SchemaName))
                {
                    bool isView = table.Kind is RelationKind.View or RelationKind.MaterializedView;
                    string icon = table.Kind switch
                    {
                        RelationKind.View or RelationKind.MaterializedView => "👁 ",
                        RelationKind.PartitionedTable => "⊞ ",
                        _ => "▤ ",
                    };
                    yield return new SchemaTreeNode(
                        isView ? SchemaNodeKind.View : SchemaNodeKind.Table,
                        $"{icon}{table.Name}",
                        SchemaName: table.Schema,
                        Table: table);
                }

                List<FunctionInfo> funcs = GetFilteredFunctions(forObject.SchemaName);
                if (funcs.Count > 0)
                {
                    yield return new SchemaTreeNode(
                        SchemaNodeKind.FunctionsFolder,
                        $"Functions ({funcs.Count})",
                        SchemaName: forObject.SchemaName);
                }

                List<EnumTypeInfo> enums = GetFilteredEnums(forObject.SchemaName);
                if (enums.Count > 0)
                {
                    yield return new SchemaTreeNode(
                        SchemaNodeKind.EnumsFolder,
                        $"Enums ({enums.Count})",
                        SchemaName: forObject.SchemaName);
                }

                List<SequenceInfo> seqs = GetFilteredSequences(forObject.SchemaName);
                if (seqs.Count > 0)
                {
                    yield return new SchemaTreeNode(
                        SchemaNodeKind.SequencesFolder,
                        $"Sequences ({seqs.Count})",
                        SchemaName: forObject.SchemaName);
                }

                break;

            case SchemaNodeKind.Table or SchemaNodeKind.View when forObject.Table is TableInfo tbl:
                foreach (ColumnInfo col in GetFilteredColumns(tbl))
                {
                    bool isFk = _snapshot.IsForeignKeyColumn(tbl, col.Name);
                    string marker = (col.IsPrimaryKey, isFk) switch
                    {
                        (true, true) => "🔑↗ ",
                        (true, false) => "🔑 ",
                        (false, true) => "↗ ",
                        _ => "· ",
                    };
                    string nullMark = col.IsNullable ? "?" : "";
                    yield return new SchemaTreeNode(
                        SchemaNodeKind.Column,
                        $"{marker}{col.Name}: {col.DataType}{nullMark}",
                        SchemaName: tbl.Schema,
                        Table: tbl,
                        Column: col);
                }

                if (tbl.Indexes.Count > 0 && (!HasActiveFilter || Matches(tbl.Name) || Matches(tbl.Schema)))
                {
                    yield return new SchemaTreeNode(
                        SchemaNodeKind.IndexesFolder,
                        $"Indexes ({tbl.Indexes.Count})",
                        SchemaName: tbl.Schema,
                        Table: tbl);
                }

                IReadOnlyList<TriggerInfo> tblTriggers = _snapshot.GetTriggersForTable(tbl);
                if (tblTriggers.Count > 0 && (!HasActiveFilter || Matches(tbl.Name) || Matches(tbl.Schema) || tblTriggers.Any(t => Matches(t.Name))))
                {
                    yield return new SchemaTreeNode(
                        SchemaNodeKind.TriggersFolder,
                        $"Triggers ({tblTriggers.Count})",
                        SchemaName: tbl.Schema,
                        Table: tbl);
                }

                break;

            case SchemaNodeKind.IndexesFolder when forObject.Table is TableInfo idxTable:
                foreach (IndexInfo idx in idxTable.Indexes)
                {
                    string tag = idx.IsPrimary ? "PK" : idx.IsUnique ? "UQ" : "IX";
                    string cols = string.Join(", ", idx.Columns);
                    yield return new SchemaTreeNode(
                        SchemaNodeKind.Index,
                        $"[{tag}] {idx.Name} ({cols})",
                        SchemaName: idxTable.Schema,
                        Table: idxTable,
                        Index: idx);
                }

                break;

            case SchemaNodeKind.TriggersFolder when forObject.Table is TableInfo trigTable:
                foreach (TriggerInfo trig in _snapshot.GetTriggersForTable(trigTable))
                {
                    if (HasActiveFilter && !Matches(trigTable.Name) && !Matches(trig.Name))
                    {
                        continue;
                    }

                    yield return new SchemaTreeNode(
                        SchemaNodeKind.Trigger,
                        $"⚡ {trig.Name} ({trig.Timing} {trig.Events} → {trig.FunctionName})",
                        SchemaName: trigTable.Schema,
                        Table: trigTable,
                        Trigger: trig);
                }

                break;

            case SchemaNodeKind.FunctionsFolder when forObject.SchemaName is not null:
                foreach (FunctionInfo fn in GetFilteredFunctions(forObject.SchemaName))
                {
                    string icon = fn.IsProcedure ? "⚙ " : "ƒ ";
                    yield return new SchemaTreeNode(
                        SchemaNodeKind.Function,
                        $"{icon}{fn.Name}({fn.Arguments}) → {fn.ReturnType}",
                        SchemaName: fn.Schema,
                        Function: fn);
                }

                break;

            case SchemaNodeKind.EnumsFolder when forObject.SchemaName is not null:
                foreach (EnumTypeInfo en in GetFilteredEnums(forObject.SchemaName))
                {
                    string preview = string.Join(", ", en.Labels.Take(4));
                    if (en.Labels.Count > 4)
                    {
                        preview += ", …";
                    }

                    yield return new SchemaTreeNode(
                        SchemaNodeKind.EnumType,
                        $"◈ {en.Name} ({preview})",
                        SchemaName: en.Schema,
                        EnumType: en);
                }

                break;

            case SchemaNodeKind.SequencesFolder when forObject.SchemaName is not null:
                foreach (SequenceInfo seq in GetFilteredSequences(forObject.SchemaName))
                {
                    yield return new SchemaTreeNode(
                        SchemaNodeKind.Sequence,
                        $"# {seq.Name}: {seq.DataType}",
                        SchemaName: seq.Schema,
                        Sequence: seq);
                }

                break;
        }
    }

    private List<TableInfo> GetFilteredTables(string schema)
    {
        IReadOnlyList<TableInfo> all = _snapshot.GetTablesInSchema(schema);
        if (!HasActiveFilter || Matches(schema))
        {
            return [.. all];
        }

        List<TableInfo> filtered = [];
        foreach (TableInfo tbl in all)
        {
            if (Matches(tbl.Name) ||
                Matches(tbl.FullName) ||
                tbl.Columns.Any(c => Matches(c.Name)) ||
                _snapshot.GetTriggersForTable(tbl).Any(t => Matches(t.Name)))
            {
                filtered.Add(tbl);
            }
        }

        return filtered;
    }

    private List<ColumnInfo> GetFilteredColumns(TableInfo table)
    {
        if (!HasActiveFilter || Matches(table.Name) || Matches(table.FullName) || Matches(table.Schema))
        {
            return [.. table.Columns];
        }

        return table.Columns.Where(c => Matches(c.Name)).ToList();
    }

    private List<FunctionInfo> GetFilteredFunctions(string schema)
    {
        IReadOnlyList<FunctionInfo> all = _snapshot.GetFunctionsInSchema(schema);
        if (!HasActiveFilter || Matches(schema))
        {
            return [.. all];
        }

        return all.Where(f => Matches(f.Name) || Matches(f.FullName)).ToList();
    }

    private List<EnumTypeInfo> GetFilteredEnums(string schema)
    {
        IReadOnlyList<EnumTypeInfo> all = _snapshot.GetEnumsInSchema(schema);
        if (!HasActiveFilter || Matches(schema))
        {
            return [.. all];
        }

        return all.Where(e => Matches(e.Name) || e.Labels.Any(Matches)).ToList();
    }

    private List<SequenceInfo> GetFilteredSequences(string schema)
    {
        IReadOnlyList<SequenceInfo> all = _snapshot.GetSequencesInSchema(schema);
        if (!HasActiveFilter || Matches(schema))
        {
            return [.. all];
        }

        return all.Where(s => Matches(s.Name)).ToList();
    }

    private bool Matches(string value)
        => value.Contains(_filter, StringComparison.OrdinalIgnoreCase);
}
