using MyDb.Core.Models;
using MyDb.Schema;
using MyDb.Tui.State;
using Terminal.Gui.Editor.Document;
using EditorCompletionItem = Terminal.Gui.Editor.Completion.CompletionItem;
using Xunit;

namespace MyDb.Tui.Tests;

public sealed class TuiStateTests
{
    [Fact]
    public void ResultTableSource_SortsNumericallyAndKeepsNullsLast()
    {
        QueryResult res = new()
        {
            Columns =
            [
                new ColumnMetadata("id", "int4", IsNumeric: true),
                new ColumnMetadata("name", "text"),
            ],
            Rows =
            [
                ["10", "Charlie"],
                [null, "NullRow"],
                ["2", "Alice"],
                ["100", "Bob"],
            ],
        };

        ResultTableSource source = new(res);

        // Asc numeric: 2, 10, 100, NULL
        source.ToggleSort(0);
        Assert.Equal(SortDirection.Ascending, source.SortDirection);
        Assert.Equal("id ▲", source.ColumnNames[0]);
        Assert.Equal("2", source[0, 0]);
        Assert.Equal("10", source[1, 0]);
        Assert.Equal("100", source[2, 0]);
        Assert.Equal("NULL", source[3, 0]);

        // Desc numeric: 100, 10, 2, NULL (NULL still at bottom)
        source.ToggleSort(0);
        Assert.Equal(SortDirection.Descending, source.SortDirection);
        Assert.Equal("id ▼", source.ColumnNames[0]);
        Assert.Equal("100", source[0, 0]);
        Assert.Equal("10", source[1, 0]);
        Assert.Equal("2", source[2, 0]);
        Assert.Equal("NULL", source[3, 0]);

        // Third toggle resets to original order
        source.ToggleSort(0);
        Assert.Equal(SortDirection.None, source.SortDirection);
        Assert.Equal("10", source[0, 0]);
    }

    [Fact]
    public void ResultTableSource_HandlesWideTables45ColumnsWithoutError()
    {
        List<ColumnMetadata> cols = Enumerable.Range(0, 45)
            .Select(i => new ColumnMetadata($"col_{i:D2}", "text"))
            .ToList();
        string?[] row = Enumerable.Range(0, 45)
            .Select(i => i % 5 == 0 ? null : $"val_{i}")
            .ToArray();

        ResultTableSource source = new(new QueryResult { Columns = cols, Rows = [row] });

        Assert.Equal(45, source.Columns);
        Assert.Equal(1, source.Rows);
        Assert.Equal("NULL", source[0, 0]);
        Assert.Equal("val_44", source[0, 44]);
    }

    [Fact]
    public void CellInspectorFormatter_PrettyPrintsJsonAndIncludesVerticalRecord()
    {
        QueryResult res = new()
        {
            Columns =
            [
                new ColumnMetadata("id", "int4", IsNumeric: true),
                new ColumnMetadata("payload", "jsonb", IsJson: true),
            ],
            Rows = [["7", "{\"user\":{\"name\":\"Alice\",\"roles\":[\"admin\"]}}"]],
        };

        ResultTableSource source = new(res);
        string text = CellInspectorFormatter.FormatCellAndRecord(source, 0, 1);

        Assert.Contains("Column: payload (jsonb)", text, StringComparison.Ordinal);
        Assert.Contains("\"name\": \"Alice\"", text, StringComparison.Ordinal);
        Assert.Contains("Vertical Record", text, StringComparison.Ordinal);
        Assert.Contains("id: 7", text, StringComparison.Ordinal);
    }

    [Fact]
    public void SchemaTreeBuilder_BuildsSchemasTablesColumnsWithPkFkMarkersAndIndexes()
    {
        TableInfo users = new("public", "users", RelationKind.Table,
        [
            new ColumnInfo("id", "bigint", false, true, null, 1),
            new ColumnInfo("org_id", "bigint", false, false, null, 2),
        ],
        [
            new IndexInfo("users_pkey", ["id"], true, true),
        ]);

        TableInfo orgs = new("public", "orgs", RelationKind.Table,
        [
            new ColumnInfo("id", "bigint", false, true, null, 1),
        ], []);

        ForeignKeyInfo fk = new("fk_users_org", "public", "users", ["org_id"], "public", "orgs", ["id"]);
        SchemaSnapshot snap = new("app", DateTimeOffset.UtcNow, ["public"], [orgs, users], [fk]);

        SchemaTreeBuilder builder = new(snap);
        IReadOnlyList<SchemaTreeNode> roots = builder.GetRootNodes();

        Assert.Single(roots);
        Assert.True(builder.CanExpand(roots[0]));

        List<SchemaTreeNode> tables = builder.GetChildren(roots[0]).ToList();
        Assert.Equal(2, tables.Count);

        SchemaTreeNode usersNode = tables.Single(t => t.Table?.Name == "users");
        List<SchemaTreeNode> userChildren = builder.GetChildren(usersNode).ToList();

        Assert.Contains(userChildren, c => c.Kind == SchemaNodeKind.Column && c.DisplayText.Contains("🔑", StringComparison.Ordinal));
        Assert.Contains(userChildren, c => c.Kind == SchemaNodeKind.Column && c.DisplayText.Contains('↗', StringComparison.Ordinal));
        SchemaTreeNode idxFolder = userChildren.Single(c => c.Kind == SchemaNodeKind.IndexesFolder);
        List<SchemaTreeNode> indexes = builder.GetChildren(idxFolder).ToList();
        Assert.Single(indexes);
        Assert.Contains("[PK]", indexes[0].DisplayText, StringComparison.Ordinal);
    }

    [Fact]
    public void SqlEditorCompletionProvider_ProducesFkJoinCompletionItems()
    {
        TableInfo users = new("public", "users", RelationKind.Table,
            [new ColumnInfo("id", "bigint", false, true, null, 1)], []);
        TableInfo orders = new("public", "orders", RelationKind.Table,
            [new ColumnInfo("id", "bigint", false, true, null, 1), new ColumnInfo("user_id", "bigint", false, false, null, 2)], []);
        ForeignKeyInfo fk = new("fk_orders_user", "public", "orders", ["user_id"], "public", "users", ["id"]);
        SchemaSnapshot snap = new("app", DateTimeOffset.UtcNow, ["public"], [users, orders], [fk]);

        SqlEditorCompletionProvider provider = new(() => snap);
        TextDocument doc = new("SELECT * FROM users u JOIN ");

        Assert.True(provider.ShouldTrigger(Terminal.Gui.Input.Key.Space.WithCtrl));
        IReadOnlyList<EditorCompletionItem> items = provider.GetCompletions(doc, doc.TextLength, string.Empty);

        Assert.NotEmpty(items);
        Assert.Equal("orders o ON o.user_id = u.id", items[0].InsertText);
        Assert.Contains("[JOIN]", items[0].Label, StringComparison.Ordinal);
    }

    [Fact]
    public void PostgreSqlHighlighting_LoadsAndHighlightsPostgreSqlSyntax()
    {
        var def = PostgreSqlHighlighting.Definition;
        Assert.NotNull(def);
        Assert.Equal("PostgreSQL", def!.Name);

        TextDocument doc = new("""
            -- comment line
            SELECT u.id::text, u.preferences->>'theme', u.preferences#>>'{notifications,email}', 'it''s ok', $1
            FROM users u
            WHERE u.created_at >= now() AND $$dollar;quoted$$ IS NOT NULL;
            """);

        using var highlighter = new Terminal.Gui.Editor.Highlighting.DocumentHighlighter(doc, def);
        for (int line = 1; line <= doc.LineCount; line++)
        {
            var highlighted = highlighter.HighlightLine(line);
            Assert.NotNull(highlighted);
        }
    }

    [Fact]
    public void ExternalEditorHelper_ResolvesAndParsesCommandLine()
    {
        string cmd = ExternalEditorHelper.ResolveEditorCommand(k => k == "VISUAL" ? "code --wait" : null);
        Assert.Equal("code --wait", cmd);

        (string exe, string args) = ExternalEditorHelper.ParseEditorCommand(cmd);
        Assert.Equal("code", exe);
        Assert.Equal("--wait", args);
    }
}
