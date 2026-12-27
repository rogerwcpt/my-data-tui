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
}

public sealed record SchemaTreeNode(
    SchemaNodeKind Kind,
    string DisplayText,
    string? SchemaName = null,
    TableInfo? Table = null,
    ColumnInfo? Column = null,
    IndexInfo? Index = null)
{
    public override string ToString() => DisplayText;
}

/// <summary>
/// TreeBuilder for Terminal.Gui TreeView&lt;SchemaTreeNode&gt; rendering schemas, tables, views,
/// columns (PK/FK/type), and indexes with optional live incremental substring filtering.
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
            if (HasActiveFilter && matchingTables.Count == 0 && !Matches(schema))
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
            SchemaNodeKind.Schema => toExpand.SchemaName is not null && GetFilteredTables(toExpand.SchemaName).Count > 0,
            SchemaNodeKind.Table or SchemaNodeKind.View => toExpand.Table is not null && (GetFilteredColumns(toExpand.Table).Count > 0 || toExpand.Table.Indexes.Count > 0),
            SchemaNodeKind.IndexesFolder => toExpand.Table is not null && toExpand.Table.Indexes.Count > 0,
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
                    string icon = isView ? "👁 " : "▤ ";
                    yield return new SchemaTreeNode(
                        isView ? SchemaNodeKind.View : SchemaNodeKind.Table,
                        $"{icon}{table.Name}",
                        SchemaName: table.Schema,
                        Table: table);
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
            if (Matches(tbl.Name) || Matches(tbl.FullName) || tbl.Columns.Any(c => Matches(c.Name)))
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

    private bool Matches(string value)
        => value.Contains(_filter, StringComparison.OrdinalIgnoreCase);
}
