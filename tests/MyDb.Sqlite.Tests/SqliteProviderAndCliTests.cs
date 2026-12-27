using Microsoft.Data.Sqlite;
using MyDb.Cli;
using MyDb.Completion;
using MyDb.Core.Config;
using MyDb.Core.Explain;
using MyDb.Core.Export;
using MyDb.Core.Models;
using MyDb.Core.Providers;
using MyDb.Schema;
using Xunit;

namespace MyDb.Sqlite.Tests;

public sealed class SqliteProviderAndCliTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly ConnectionProfile _profile;

    public SqliteProviderAndCliTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"mydb-sqlite-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "northwind.db");
        _profile = new ConnectionProfile
        {
            Name = "sqlite-local",
            Dialect = DatabaseDialect.Sqlite,
            Database = _dbPath,
            ReadOnly = false,
        };

        SeedSampleDatabase(_dbPath);
    }

    private static void SeedSampleDatabase(string dbPath)
    {
        using SqliteConnection conn = new($"Data Source={dbPath};Foreign Keys=True");
        conn.Open();

        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE users (
                id INTEGER PRIMARY KEY,
                email TEXT NOT NULL UNIQUE,
                preferences JSON
            );

            CREATE TABLE orders (
                id INTEGER PRIMARY KEY,
                user_id INTEGER NOT NULL REFERENCES users(id),
                total_cents INTEGER NOT NULL
            );

            CREATE INDEX idx_orders_user ON orders(user_id);

            CREATE VIEW active_orders AS
                SELECT o.id, o.user_id, o.total_cents FROM orders o;

            CREATE TRIGGER trg_orders_after_insert AFTER INSERT ON orders
            BEGIN
                SELECT 1;
            END;

            INSERT INTO users (id, email, preferences) VALUES
                (1, 'alice@example.com', '{"theme":"dark","notifications":{"email":true,"sms":false}}'),
                (2, 'bob@example.com', '{"theme":"light","billing":{"plan":"pro"}}');

            INSERT INTO orders (id, user_id, total_cents) VALUES
                (10, 1, 2500),
                (11, 1, 4900),
                (12, 2, 1200),
                (13, 2, 9900),
                (14, 1, 3100);
            """;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task Introspector_DiscoversTablesViewsColumnsFksIndexesTriggersAndJsonPaths()
    {
        await using SqliteDatabaseProvider provider = new();
        SchemaSnapshot snap = await provider.Introspector.IntrospectAsync(_profile);

        Assert.Contains("main", snap.Schemas);
        TableInfo? users = snap.FindTable("main", "users");
        TableInfo? orders = snap.FindTable("main", "orders");
        TableInfo? view = snap.FindTable("main", "active_orders");

        Assert.NotNull(users);
        Assert.NotNull(orders);
        Assert.NotNull(view);
        Assert.Equal(RelationKind.View, view!.Kind);

        ColumnInfo? idCol = users!.FindColumn("id");
        Assert.NotNull(idCol);
        Assert.True(idCol!.IsPrimaryKey);

        ColumnInfo? prefsCol = users.FindColumn("preferences");
        Assert.NotNull(prefsCol);
        Assert.NotNull(prefsCol!.JsonPaths);
        Assert.Contains("theme", prefsCol.JsonPaths!);
        Assert.Contains("notifications.email", prefsCol.JsonPaths!);
        Assert.Contains("billing.plan", prefsCol.JsonPaths!);

        IReadOnlyList<ForeignKeyInfo> outFks = snap.GetOutboundForeignKeys(orders!);
        Assert.Single(outFks);
        Assert.Equal("users", outFks[0].ToTable);
        Assert.Equal(["user_id"], outFks[0].FromColumns);
        Assert.Equal(["id"], outFks[0].ToColumns);

        Assert.Contains(orders.Indexes, i => i.Name == "idx_orders_user");
        Assert.Single(snap.GetTriggersForTable(orders));
    }

    [Fact]
    public async Task CompletionEngine_WorksWithIntrospectedSqliteSnapshotForFkJoinAndJsonExtract()
    {
        await using SqliteDatabaseProvider provider = new();
        SchemaSnapshot snap = await provider.Introspector.IntrospectAsync(_profile);

        // FK JOIN completion emits unqualified SQLite table name ("orders o ON o.user_id = u.id")
        string joinSql = "SELECT * FROM users u JOIN ";
        IReadOnlyList<CompletionItem> joinItems = SqlCompletionEngine.Complete(
            joinSql, joinSql.Length, snap, new CompletionOptions { Dialect = "sqlite" });

        Assert.NotEmpty(joinItems);
        Assert.Equal(CompletionItemKind.JoinSnippet, joinItems[0].Kind);
        Assert.Equal("orders o ON o.user_id = u.id", joinItems[0].InsertText);

        // JSON path completion on sampled SQLite JSON column (both with FROM and before FROM is typed)
        string jsonPrefix = "SELECT json_extract(u.preferences, '$.notifications.";
        string jsonSql = jsonPrefix + "') FROM users u";
        IReadOnlyList<CompletionItem> jsonItems = SqlCompletionEngine.Complete(
            jsonSql, jsonPrefix.Length, snap, new CompletionOptions { Dialect = "sqlite" });

        Assert.Contains(jsonItems, i => i.Kind == CompletionItemKind.JsonKey && i.Label == "email");
        Assert.Contains(jsonItems, i => i.Kind == CompletionItemKind.JsonKey && i.Label == "sms");

        IReadOnlyList<CompletionItem> beforeFromItems = SqlCompletionEngine.Complete(
            jsonPrefix, jsonPrefix.Length, snap, new CompletionOptions { Dialect = "sqlite" });
        Assert.Contains(beforeFromItems, i => i.Kind == CompletionItemKind.JsonKey && i.Label == "email");
    }

    [Fact]
    public async Task Executor_EnforcesReadOnlyAndParsesExplainQueryPlan()
    {
        await using SqliteDatabaseProvider provider = new();

        QueryResult selectRes = await provider.Executor.ExecuteAsync(
            _profile,
            "SELECT id, email FROM users ORDER BY id",
            new QueryExecutionOptions(MaxRows: 10, ReadOnly: true));

        Assert.Equal(2, selectRes.Rows.Count);
        Assert.Equal("alice@example.com", selectRes.Rows[0][1]);

        // ReadOnly execution blocks writes at SQLite engine level too
        await Assert.ThrowsAsync<SqliteException>(async () =>
            await provider.Executor.ExecuteAsync(
                _profile with { ReadOnly = true },
                "DELETE FROM orders WHERE id = 10",
                new QueryExecutionOptions(MaxRows: 10, ReadOnly: true)));

        // EXPLAIN QUERY PLAN parses into ExplainPlanResult tree
        ExplainPlanResult plan = await provider.ExplainAsync(
            _profile,
            "SELECT * FROM orders WHERE user_id = 1");

        Assert.NotNull(plan.Root);
        string tree = ExplainPlanParser.FormatAsTextTree(plan);
        Assert.Contains("orders", tree, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("idx_orders_user", tree, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TabSession_SupportsTransactionsLazyPaginationAndFullStreamingExport()
    {
        await using SqliteDatabaseProvider provider = new();
        await using ITabSession session = provider.CreateTabSession(_profile);

        // Lazy pagination: MaxRows=2 leaves 3 rows parked
        QueryResult page1 = await session.ExecuteAsync(
            "SELECT id, total_cents FROM orders ORDER BY id",
            new QueryExecutionOptions(MaxRows: 2));

        Assert.Equal(2, page1.Rows.Count);
        Assert.True(page1.WasTruncated);
        Assert.True(session.HasMoreRows);

        // Full export drains remaining rows into CSV
        string csvPath = Path.Combine(_tempDir, "orders.csv");
        FullExportOutcome exportOutcome = await FullResultExporter.ExportFromTabSessionAsync(
            session,
            page1,
            "SELECT id, total_cents FROM orders ORDER BY id",
            OutputFormat.Csv,
            csvPath,
            exportFullResultSet: true);

        Assert.True(exportOutcome.ExportedFullResultSet);
        Assert.Equal(5, exportOutcome.RowsExported);
        Assert.False(session.HasMoreRows);
        string[] lines = await File.ReadAllLinesAsync(csvPath);
        Assert.Equal(6, lines.Length); // header + 5 rows

        // Manual transaction tracking + rollback
        await session.ExecuteAsync("BEGIN;", new QueryExecutionOptions(MaxRows: 1));
        Assert.Equal(SessionTransactionState.InTransaction, session.TransactionState);

        await session.ExecuteAsync("INSERT INTO orders (id, user_id, total_cents) VALUES (99, 1, 500);", new QueryExecutionOptions(MaxRows: 1));
        await session.RollbackAsync();
        Assert.Equal(SessionTransactionState.Idle, session.TransactionState);

        QueryResult verify = await session.ExecuteAsync("SELECT COUNT(*) FROM orders", new QueryExecutionOptions(MaxRows: 1));
        Assert.Equal("5", verify.Rows[0][0]);
    }

    [Fact]
    public async Task Cli_EndToEnd_QueryExplainSchemaCompleteAndWriteGuardOnSqlite()
    {
        ProfileStore store = new(_tempDir);
        store.Save(new ProfilesConfig
        {
            DefaultProfile = _profile.Name,
            Profiles = [_profile],
        });

        int validateExit = await Program.BuildRootCommand()
            .Parse(["--config-dir", _tempDir, "profiles", "validate"])
            .InvokeAsync();
        Assert.Equal(Program.ExitOk, validateExit);

        int queryExit = await Program.BuildRootCommand()
            .Parse(["--config-dir", _tempDir, "query", "-p", _profile.Name, "SELECT id, email FROM users ORDER BY id", "--format", "json"])
            .InvokeAsync();
        Assert.Equal(Program.ExitOk, queryExit);

        int blockedExit = await Program.BuildRootCommand()
            .Parse(["--config-dir", _tempDir, "query", "-p", _profile.Name, "DELETE FROM orders WHERE id = 10"])
            .InvokeAsync();
        Assert.Equal(Program.ExitWriteBlocked, blockedExit);

        int schemaExit = await Program.BuildRootCommand()
            .Parse(["--config-dir", _tempDir, "schema", "-p", _profile.Name, "--format", "json"])
            .InvokeAsync();
        Assert.Equal(Program.ExitOk, schemaExit);

        int explainExit = await Program.BuildRootCommand()
            .Parse(["--config-dir", _tempDir, "explain", "-p", _profile.Name, "SELECT * FROM orders WHERE user_id = 1"])
            .InvokeAsync();
        Assert.Equal(Program.ExitOk, explainExit);

        int completeExit = await Program.BuildRootCommand()
            .Parse(["--config-dir", _tempDir, "complete", "-p", _profile.Name, "--sql", "SELECT * FROM users u JOIN ", "--format", "json"])
            .InvokeAsync();
        Assert.Equal(Program.ExitOk, completeExit);

        int sigExit = await Program.BuildRootCommand()
            .Parse(["--config-dir", _tempDir, "complete", "-p", _profile.Name, "--sql", "SELECT strftime('%Y', ", "--signature", "--format", "json"])
            .InvokeAsync();
        Assert.Equal(Program.ExitOk, sigExit);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
