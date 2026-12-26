using System.Text.Json;
using MyDb.Core.Config;
using MyDb.Core.Export;
using MyDb.Core.History;
using MyDb.Core.Models;
using Xunit;

namespace MyDb.Core.Tests;

public sealed class ExporterAndStorageTests
{
    private static QueryResult SampleResult() => new()
    {
        Columns =
        [
            new ColumnMetadata("id", "int4", IsNumeric: true),
            new ColumnMetadata("name", "text"),
            new ColumnMetadata("meta", "jsonb", IsJson: true),
        ],
        Rows =
        [
            ["1", "Alice, \"The Boss\"", "{\"role\":\"admin\"}"],
            ["2", null, null],
        ],
        ElapsedMs = 12,
    };

    [Fact]
    public void ResultExporter_Csv_EscapesQuotesCommasAndNulls()
    {
        string csv = ResultExporter.FormatToString(SampleResult(), OutputFormat.Csv);
        string[] lines = csv.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(3, lines.Length);
        Assert.Equal("id,name,meta", lines[0]);
        Assert.Equal("1,\"Alice, \"\"The Boss\"\"\",\"{\"\"role\"\":\"\"admin\"\"}\"", lines[1]);
        Assert.Equal("2,,", lines[2]);
    }

    [Fact]
    public void ResultExporter_Json_ParsesJsonColumnsAndNulls()
    {
        string json = ResultExporter.FormatToString(SampleResult(), OutputFormat.Json);
        using JsonDocument doc = JsonDocument.Parse(json);

        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal(2, doc.RootElement.GetArrayLength());
        Assert.Equal("admin", doc.RootElement[0].GetProperty("meta").GetProperty("role").GetString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement[1].GetProperty("name").ValueKind);
    }

    [Fact]
    public void ResultExporter_Jsonl_EmitsOneJsonObjectPerLine()
    {
        string jsonl = ResultExporter.FormatToString(SampleResult(), OutputFormat.Jsonl);
        string[] lines = jsonl.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(2, lines.Length);
        using JsonDocument row0 = JsonDocument.Parse(lines[0]);
        Assert.Equal("1", row0.RootElement.GetProperty("id").GetString());
    }

    [Fact]
    public void ResultExporter_TableAndMarkdown_IncludeHeadersAndNulls()
    {
        string table = ResultExporter.FormatToString(SampleResult(), OutputFormat.Table);
        Assert.Contains("id", table, StringComparison.Ordinal);
        Assert.Contains("NULL", table, StringComparison.Ordinal);

        string md = ResultExporter.FormatToString(SampleResult(), OutputFormat.Markdown);
        Assert.Contains("| id | name | meta |", md, StringComparison.Ordinal);
        Assert.Contains("_NULL_", md, StringComparison.Ordinal);
    }

    [Fact]
    public void HistoryStore_AppendsFiltersAndSkipsCorruptLines()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"mydb-hist-{Guid.NewGuid():N}");
        try
        {
            HistoryStore store = new(tempDir);
            store.Append(new QueryHistoryEntry
            {
                Timestamp = DateTimeOffset.UtcNow.AddMinutes(-2),
                Profile = "local",
                Database = "dev",
                Sql = "SELECT * FROM users",
                ElapsedMs = 4,
                Rows = 10,
                Ok = true,
            });
            File.AppendAllText(store.HistoryPath, "{not valid json\n");
            store.Append(new QueryHistoryEntry
            {
                Timestamp = DateTimeOffset.UtcNow,
                Profile = "prod-ro",
                Database = "prod",
                Sql = "SELECT * FROM orders JOIN users ON orders.user_id = users.id",
                ElapsedMs = 20,
                Rows = 50,
                Ok = true,
            });

            IReadOnlyList<QueryHistoryEntry> all = store.ReadRecent(10);
            Assert.Equal(2, all.Count);
            Assert.Equal("prod-ro", all[0].Profile);

            IReadOnlyList<QueryHistoryEntry> filtered = store.ReadRecent(10, profile: "local", search: "users");
            Assert.Single(filtered);
            Assert.Equal("SELECT * FROM users", filtered[0].Sql);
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
    public void SettingsStore_DefaultsAndRoundTrip()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"mydb-settings-{Guid.NewGuid():N}");
        try
        {
            SettingsStore store = new(tempDir);
            AppSettings defaults = store.Load();
            Assert.Equal(1000, defaults.DefaultMaxRows);
            Assert.Equal("dark", defaults.Theme);

            store.Save(defaults with { DefaultMaxRows = 500, Theme = "light" });
            AppSettings loaded = store.Load();
            Assert.Equal(500, loaded.DefaultMaxRows);
            Assert.Equal("light", loaded.Theme);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
