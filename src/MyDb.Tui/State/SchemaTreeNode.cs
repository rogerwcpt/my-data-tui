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
/// TreeBuilder for Terminal.Gui TreeView&lt;SchemaTreeNode&gt; rendering schemas, tables, views, columns (PK/FK/type), and indexes.
/// </summary>
public sealed class SchemaTreeBuilder : ITreeBuilder<SchemaTreeNode>
{
    private readonly SchemaSnapshot _snapshot;

    public SchemaTreeBuilder(SchemaSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _snapshot = snapshot;
    }

    public bool SupportsCanExpand => true;

    public IReadOnlyList<SchemaTreeNode> GetRootNodes()
    {
        List<SchemaTreeNode> roots = [];
        foreach (string schema in _snapshot.Schemas)
        {
            int count = _snapshot.GetTablesInSchema(schema).Count;
            roots.Add(new SchemaTreeNode(SchemaNodeKind.Schema, $"{schema} ({count})", SchemaName: schema));
        }

        return roots;
    }

    public bool CanExpand(SchemaTreeNode toExpand)
    {
        return toExpand.Kind switch
        {
            SchemaNodeKind.Schema => toExpand.SchemaName is not null && _snapshot.GetTablesInSchema(toExpand.SchemaName).Count > 0,
            SchemaNodeKind.Table or SchemaNodeKind.View => toExpand.Table is not null && (toExpand.Table.Columns.Count > 0 || toExpand.Table.Indexes.Count > 0),
            SchemaNodeKind.IndexesFolder => toExpand.Table is not null && toExpand.Table.Indexes.Count > 0,
            _ => false,
        };
    }

    public IEnumerable<SchemaTreeNode> GetChildren(SchemaTreeNode forObject)
    {
        switch (forObject.Kind)
        {
            case SchemaNodeKind.Schema when forObject.SchemaName is not null:
                foreach (TableInfo table in _snapshot.GetTablesInSchema(forObject.SchemaName))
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
                foreach (ColumnInfo col in tbl.Columns)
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

                if (tbl.Indexes.Count > 0)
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
}
