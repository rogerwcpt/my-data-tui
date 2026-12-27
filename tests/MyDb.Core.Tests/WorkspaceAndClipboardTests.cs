using System.Text.Json;
using MyDb.Core.Config;
using MyDb.Core.Export;
using MyDb.Core.Models;
using Xunit;

namespace MyDb.Core.Tests;

public sealed class WorkspaceAndClipboardTests
{
    [Fact]
    public void WorkspaceStore_SaveAndLoad_RoundTripsTabsCaretAndPanes()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"mydb-ws-{Guid.NewGuid():N}");
        try
        {
            WorkspaceStore store = new(tempDir);
            WorkspaceState state = new()
            {
                LastProfileName = "prod-ro",
                ActiveTabIndex = 1,
                SchemaVisible = false,
                InspectorVisible = true,
                Tabs =
                [
                    new SavedQueryTab { Title = "Query 1", Sql = "SELECT 1;", CaretOffset = 9 },
                    new SavedQueryTab { Title = "Orders", Sql = "SELECT * FROM orders;", CaretOffset = 14 },
                ],
            };

            store.Save(state);
            WorkspaceState loaded = store.Load();

            Assert.Equal("prod-ro", loaded.LastProfileName);
            Assert.Equal(1, loaded.ActiveTabIndex);
            Assert.False(loaded.SchemaVisible);
            Assert.True(loaded.InspectorVisible);
            Assert.Equal(2, loaded.Tabs.Count);
            Assert.Equal("Orders", loaded.Tabs[1].Title);
            Assert.Equal(14, loaded.Tabs[1].CaretOffset);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void WorkspaceStore_CorruptJson_ReturnsCleanDefaultState()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"mydb-ws-bad-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            WorkspaceStore store = new(tempDir);
            File.WriteAllText(store.WorkspacePath, "{not valid json");

            WorkspaceState loaded = store.Load();
            Assert.Empty(loaded.Tabs);
            Assert.True(loaded.SchemaVisible);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ResultClipboardFormatter_FormatsCellCsvJsonAndInsert()
    {
        ColumnMetadata[] cols =
        [
            new("id", "int8", IsNumeric: true),
            new("email", "text"),
            new("is_active", "bool"),
            new("meta", "jsonb", IsJson: true),
            new("note", "text"),
        ];
        string?[] row = ["42", "o'connor@acme.io", "true", "{\"tier\":\"pro\"}", null];

        Assert.Equal("o'connor@acme.io", ResultClipboardFormatter.FormatCell(cols, row, 1));
        Assert.Equal("NULL", ResultClipboardFormatter.FormatCell(cols, row, 4));

        string csv = ResultClipboardFormatter.FormatRowAsCsv(cols, row);
        Assert.StartsWith("42,o'connor@acme.io,true,", csv, StringComparison.Ordinal);

        string json = ResultClipboardFormatter.FormatRowAsJson(cols, row, indented: false);
        using JsonDocument doc = JsonDocument.Parse(json);
        Assert.Equal("pro", doc.RootElement.GetProperty("meta").GetProperty("tier").GetString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("note").ValueKind);

        string insert = ResultClipboardFormatter.FormatRowAsInsert(cols, row, "public.users");
        Assert.Equal(
            "INSERT INTO public.users (id, email, is_active, meta, note) VALUES (42, 'o''connor@acme.io', TRUE, '{\"tier\":\"pro\"}'::jsonb, NULL);",
            insert);
    }

    [Theory]
    [InlineData("SELECT u.email FROM users u JOIN orders o ON o.user_id = u.id", "users")]
    [InlineData("SELECT * FROM analytics.events WHERE id = 1", "analytics.events")]
    [InlineData("SELECT 1", "table_name")]
    public void ResultClipboardFormatter_InfersTargetTableName(string sql, string expected)
    {
        Assert.Equal(expected, ResultClipboardFormatter.InferTargetTableName(sql));
    }
}
