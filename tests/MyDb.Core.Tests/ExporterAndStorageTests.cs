using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using MyDb.Core.Config;
using MyDb.Core.Explain;
using MyDb.Core.Export;
using MyDb.Core.History;
using MyDb.Core.Models;
using MyDb.Core.Providers;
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
            Assert.Equal(500, defaults.DefaultMaxRows);
            Assert.Equal("dark", defaults.Theme);

            store.Save(defaults with { DefaultMaxRows = 250, Theme = "light" });
            AppSettings loaded = store.Load();
            Assert.Equal(250, loaded.DefaultMaxRows);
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

    [Fact]
    public void XlsxWorkbookWriter_WritesValidOoxmlWithTypedCellsAndSanitization()
    {
        ColumnMetadata[] columns =
        [
            new("id", "int4", IsNumeric: true),
            new("snowflake_id", "int8", IsNumeric: true),
            new("active", "bool"),
            new("note", "text"),
            new("amount", "numeric", IsNumeric: true),
        ];

        using MemoryStream ms = new();
        using (XlsxWorkbookWriter writer = new(ms, columns, leaveOpen: true))
        {
            writer.WriteRow(["42", "1234567890123456789", "true", "Hello\u0000\u0007 World  ", "19.95"]);
            writer.WriteRow(["7", "00123", "false", null, "-3.5"]);
            writer.Complete();
            Assert.Equal(2, writer.RowsWritten);
        }

        ms.Position = 0;
        using ZipArchive zip = new(ms, ZipArchiveMode.Read);
        Assert.NotNull(zip.GetEntry("[Content_Types].xml"));
        Assert.NotNull(zip.GetEntry("_rels/.rels"));
        Assert.NotNull(zip.GetEntry("xl/workbook.xml"));
        Assert.NotNull(zip.GetEntry("xl/_rels/workbook.xml.rels"));
        Assert.NotNull(zip.GetEntry("xl/styles.xml"));
        ZipArchiveEntry sheetEntry = zip.GetEntry("xl/worksheets/sheet1.xml")!;
        Assert.NotNull(sheetEntry);

        XDocument sheetDoc = XDocument.Load(sheetEntry.Open());
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

        List<XElement> rows = sheetDoc.Descendants(ns + "row").ToList();
        Assert.Equal(3, rows.Count); // header + 2 data rows

        // Header row has style 1
        Assert.Equal("1", rows[0].Elements(ns + "c").First().Attribute("s")?.Value);
        Assert.Equal("id", rows[0].Elements(ns + "c").First().Value);

        // Row 1: 42 numeric, 19-digit bigint kept as inlineStr to prevent Excel precision loss, bool as 'b', control chars stripped
        Dictionary<string, XElement> r1 = rows[1].Elements(ns + "c").ToDictionary(e => e.Attribute("r")!.Value);
        Assert.Equal("n", r1["A2"].Attribute("t")?.Value);
        Assert.Equal("42", r1["A2"].Element(ns + "v")?.Value);
        Assert.Equal("inlineStr", r1["B2"].Attribute("t")?.Value);
        Assert.Equal("1234567890123456789", r1["B2"].Value);
        Assert.Equal("b", r1["C2"].Attribute("t")?.Value);
        Assert.Equal("1", r1["C2"].Element(ns + "v")?.Value);
        Assert.Equal("inlineStr", r1["D2"].Attribute("t")?.Value);
        Assert.Equal("Hello World  ", r1["D2"].Value);
        Assert.Equal("n", r1["E2"].Attribute("t")?.Value);
        Assert.Equal("19.95", r1["E2"].Element(ns + "v")?.Value);

        // Row 2: leading-zero number preserved as inlineStr, NULL omitted, negative decimal as numeric
        Dictionary<string, XElement> r2 = rows[2].Elements(ns + "c").ToDictionary(e => e.Attribute("r")!.Value);
        Assert.Equal("inlineStr", r2["B3"].Attribute("t")?.Value);
        Assert.Equal("00123", r2["B3"].Value);
        Assert.False(r2.ContainsKey("D3"));
        Assert.Equal("-3.5", r2["E3"].Element(ns + "v")?.Value);

        // Frozen header pane and autoFilter present
        Assert.NotNull(sheetDoc.Descendants(ns + "pane").FirstOrDefault());
        Assert.Equal("A1:E3", sheetDoc.Descendants(ns + "autoFilter").First().Attribute("ref")?.Value);
    }

    [Fact]
    public void XlsxWorkbookWriter_ToColumnLetter_HandlesSingleAndMultiLetterColumns()
    {
        Assert.Equal("A", XlsxWorkbookWriter.ToColumnLetter(0));
        Assert.Equal("Z", XlsxWorkbookWriter.ToColumnLetter(25));
        Assert.Equal("AA", XlsxWorkbookWriter.ToColumnLetter(26));
        Assert.Equal("AZ", XlsxWorkbookWriter.ToColumnLetter(51));
        Assert.Equal("BA", XlsxWorkbookWriter.ToColumnLetter(52));
        Assert.Equal("XFD", XlsxWorkbookWriter.ToColumnLetter(16_383));
    }

    [Fact]
    public void ResultExporter_XlsxTextWriterOverload_ThrowsClearNotSupportedException()
    {
        using StringWriter sw = new();
        Assert.Throws<NotSupportedException>(() => ResultExporter.Write(SampleResult(), OutputFormat.Xlsx, sw));
    }

    [Fact]
    public async Task FullResultExporter_DrainsParkedReaderAndReStreamsOnSecondExport()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"mydb-export-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            ColumnMetadata[] cols = [new("id", "int4", IsNumeric: true), new("label", "text")];
            List<string?[]> allRows = Enumerable.Range(1, 1200)
                .Select(i => new string?[] { i.ToString(System.Globalization.CultureInfo.InvariantCulture), $"row-{i}" })
                .ToList();

            QueryResult firstPage = new()
            {
                Columns = cols,
                Rows = allRows.Take(500).ToList(),
                WasTruncated = true,
            };

            FakeTabSession fakeSession = new(cols, allRows.Skip(500).ToList(), allRows);

            // First export (CSV) drains parked reader without re-running SQL
            string csvPath = Path.Combine(tempDir, "full.csv");
            FullExportOutcome csvOutcome = await FullResultExporter.ExportFromTabSessionAsync(
                fakeSession,
                firstPage,
                "SELECT id, label FROM items",
                OutputFormat.Csv,
                csvPath,
                exportFullResultSet: true);

            Assert.True(csvOutcome.ExportedFullResultSet);
            Assert.Equal(1200, csvOutcome.RowsExported);
            Assert.Equal(1, fakeSession.DrainCalls);
            Assert.Equal(0, fakeSession.StreamQueryCalls);
            Assert.False(fakeSession.HasMoreRows);

            string[] csvLines = File.ReadAllLines(csvPath);
            Assert.Equal(1201, csvLines.Length); // header + 1200 rows
            Assert.Equal("1,row-1", csvLines[1]);
            Assert.Equal("500,row-500", csvLines[500]);
            Assert.Equal("501,row-501", csvLines[501]);
            Assert.Equal("1200,row-1200", csvLines[1200]);

            // Second export (XLSX) after parked reader is drained re-streams the read-only query
            string xlsxPath = Path.Combine(tempDir, "full.xlsx");
            FullExportOutcome xlsxOutcome = await FullResultExporter.ExportFromTabSessionAsync(
                fakeSession,
                firstPage,
                "SELECT id, label FROM items",
                OutputFormat.Xlsx,
                xlsxPath,
                exportFullResultSet: true);

            Assert.True(xlsxOutcome.ExportedFullResultSet);
            Assert.Equal(1200, xlsxOutcome.RowsExported);
            Assert.Equal(1, fakeSession.StreamQueryCalls);

            using ZipArchive zip = ZipFile.OpenRead(xlsxPath);
            XDocument sheetDoc = XDocument.Load(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
            XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            Assert.Equal(1201, sheetDoc.Descendants(ns + "row").Count());

            // Write query with closed cursor must NOT re-execute write; falls back to loaded rows with warning
            string safePath = Path.Combine(tempDir, "write-safe.csv");
            FullExportOutcome writeOutcome = await FullResultExporter.ExportFromTabSessionAsync(
                fakeSession,
                firstPage,
                "INSERT INTO items(label) VALUES ('x') RETURNING id, label",
                OutputFormat.Csv,
                safePath,
                exportFullResultSet: true);

            Assert.False(writeOutcome.ExportedFullResultSet);
            Assert.Equal(500, writeOutcome.RowsExported);
            Assert.Equal(1, fakeSession.StreamQueryCalls); // did NOT re-run write
            Assert.False(string.IsNullOrEmpty(writeOutcome.Warning));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class FakeTabSession(
        IReadOnlyList<ColumnMetadata> columns,
        List<string?[]> remainingRows,
        List<string?[]> fullRows) : ITabSession
    {
        private bool _hasMore = remainingRows.Count > 0;

        public int DrainCalls { get; private set; }
        public int StreamQueryCalls { get; private set; }

        public ConnectionProfile Profile { get; } = new() { Name = "fake", Database = "fake" };
        public bool IsConnected => true;
        public SessionTransactionState TransactionState => SessionTransactionState.Idle;
        public bool HasMoreRows => _hasMore;

        public void CancelActiveQuery() { }

        public Task<QueryResult> ExecuteAsync(string sql, QueryExecutionOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult(new QueryResult { Columns = columns, Rows = fullRows });

        public Task<QueryResult> FetchNextPageAsync(int pageSize = QueryExecutionOptions.DefaultPageSize, CancellationToken cancellationToken = default)
            => Task.FromResult(new QueryResult());

        public Task<long> DrainRemainingRowsAsync(Action<string?[]> onRow, CancellationToken cancellationToken = default)
        {
            DrainCalls++;
            long count = 0;
            foreach (string?[] row in remainingRows)
            {
                onRow(row);
                count++;
            }

            _hasMore = false;
            return Task.FromResult(count);
        }

        public Task<StreamedQuerySummary> ExecuteStreamingAsync(
            string sql,
            QueryExecutionOptions options,
            Action<IReadOnlyList<ColumnMetadata>> onColumns,
            Action<string?[]> onRow,
            CancellationToken cancellationToken = default)
        {
            StreamQueryCalls++;
            onColumns(columns);
            foreach (string?[] row in fullRows)
            {
                onRow(row);
            }

            return Task.FromResult(new StreamedQuerySummary(columns, fullRows.Count, 1));
        }

        public Task<ExplainPlanResult> ExplainAsync(string sql, bool analyze = false, int commandTimeoutSeconds = 30, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<QueryResult> CommitAsync(CancellationToken cancellationToken = default) => Task.FromResult(new QueryResult());
        public Task<QueryResult> RollbackAsync(CancellationToken cancellationToken = default) => Task.FromResult(new QueryResult());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
