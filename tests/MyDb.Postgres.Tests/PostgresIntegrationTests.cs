using MyDb.Core.Models;
using MyDb.Postgres;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace MyDb.Postgres.Tests;

[Trait("Category", "Integration")]
public sealed class PostgresIntegrationTests : IAsyncLifetime
{
    private PostgreSqlContainer? _container;
    private ConnectionProfile? _profile;
    private string? _password;

    public async Task InitializeAsync()
    {
        _container = new PostgreSqlBuilder("postgres:17-alpine")
            .WithDatabase("mydb_test")
            .WithUsername("postgres")
            .WithPassword("postgres")
            .Build();

        await _container.StartAsync();
        NpgsqlConnectionStringBuilder csb = new(_container.GetConnectionString());
        _password = csb.Password;
        _profile = new ConnectionProfile
        {
            Name = "test-pg",
            Host = csb.Host!,
            Port = csb.Port,
            Database = csb.Database!,
            Username = csb.Username!,
        };

        await using PostgresQueryExecutor executor = new();
        await executor.ExecuteAsync(
            _profile,
            """
            CREATE TABLE users (
                id SERIAL PRIMARY KEY,
                email TEXT NOT NULL,
                tags TEXT[],
                meta JSONB,
                note TEXT
            );
            INSERT INTO users (email, tags, meta, note) VALUES
                ('alice@example.com', ARRAY['admin', 'dev'], '{"tier":"pro"}'::jsonb, NULL),
                ('bob@example.com', ARRAY['viewer'], '{"tier":"free"}'::jsonb, 'hello'),
                ('carol@example.com', ARRAY[]::text[], NULL, 'third');
            """,
            new QueryExecutionOptions(MaxRows: 100),
            passwordOverride: _password);
    }

    public async Task DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    [Fact]
    public async Task ExecuteAsync_StreamsTypesAndRespectsRowCap()
    {
        await using PostgresQueryExecutor executor = new();
        QueryResult result = await executor.ExecuteAsync(
            _profile!,
            "SELECT id, email, tags, meta, note FROM users ORDER BY id",
            new QueryExecutionOptions(MaxRows: 2),
            passwordOverride: _password);

        Assert.Equal(5, result.Columns.Count);
        Assert.True(result.Columns[0].IsNumeric);
        Assert.True(result.Columns[3].IsJson);
        Assert.Equal(2, result.Rows.Count);
        Assert.True(result.WasTruncated);
        Assert.Equal("alice@example.com", result.Rows[0][1]);
        Assert.Equal("{admin,dev}", result.Rows[0][2]);
        Assert.Contains("pro", result.Rows[0][3]!, StringComparison.Ordinal);
        Assert.Null(result.Rows[0][4]);
    }

    [Fact]
    public async Task ExecuteAsync_ReadOnlyProfile_RejectsWritesAtServer()
    {
        ConnectionProfile roProfile = _profile! with { ReadOnly = true };
        await using PostgresQueryExecutor executor = new();

        await Assert.ThrowsAsync<PostgresException>(async () =>
            await executor.ExecuteAsync(
                roProfile,
                "DELETE FROM users WHERE id = 1",
                new QueryExecutionOptions(ReadOnly: true),
                passwordOverride: _password));
    }

    [Fact]
    public async Task ExecuteAsync_CancelsLongRunningQuery()
    {
        await using PostgresQueryExecutor executor = new();
        using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(400));

        await Assert.ThrowsAnyAsync<Exception>(async () =>
            await executor.ExecuteAsync(
                _profile!,
                "SELECT pg_sleep(10)",
                new QueryExecutionOptions(CommandTimeoutSeconds: 30),
                passwordOverride: _password,
                cancellationToken: cts.Token));
    }

    [Fact]
    public async Task TabSession_PreservesTempTablesAcrossExecutions()
    {
        await using PostgresTabSession session = new(_profile!, _password);
        await session.ExecuteAsync("CREATE TEMP TABLE session_scratch (v INT)", new QueryExecutionOptions());
        await session.ExecuteAsync("INSERT INTO session_scratch VALUES (42)", new QueryExecutionOptions());
        QueryResult res = await session.ExecuteAsync("SELECT v FROM session_scratch", new QueryExecutionOptions());

        Assert.Single(res.Rows);
        Assert.Equal("42", res.Rows[0][0]);
    }

    [Fact]
    public async Task SchemaIntrospector_DiscoversTablesColumnsPksFksAndIndexes()
    {
        await using PostgresQueryExecutor executor = new();
        await executor.ExecuteAsync(
            _profile!,
            """
            CREATE TABLE IF NOT EXISTS orders (
                id SERIAL PRIMARY KEY,
                user_id INT NOT NULL REFERENCES users(id),
                total NUMERIC(10, 2) NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_orders_user_id ON orders(user_id);
            """,
            new QueryExecutionOptions(),
            passwordOverride: _password);

        PostgresSchemaIntrospector introspector = new(executor);
        MyDb.Schema.SchemaSnapshot snapshot = await introspector.IntrospectAsync(_profile!, _password);

        MyDb.Schema.TableInfo? users = snapshot.FindTable("public", "users");
        MyDb.Schema.TableInfo? orders = snapshot.FindTable("public", "orders");

        Assert.NotNull(users);
        Assert.NotNull(orders);
        Assert.True(users!.FindColumn("id")!.IsPrimaryKey);
        Assert.True(snapshot.IsForeignKeyColumn(orders!, "user_id"));
        Assert.Contains(snapshot.GetInboundForeignKeys(users), fk => fk.FromTable == "orders");
        Assert.Contains(orders.Indexes, idx => idx.Name == "idx_orders_user_id");
    }

    [Fact]
    public async Task TabSession_StreamsMultiplePagesViaFetchNextPage()
    {
        await using PostgresTabSession session = new(_profile!, _password);

        QueryResult page1 = await session.ExecuteAsync(
            "SELECT g AS n FROM generate_series(1, 25) AS g",
            new QueryExecutionOptions(MaxRows: 10));

        Assert.Equal(10, page1.Rows.Count);
        Assert.True(page1.WasTruncated);
        Assert.True(session.HasMoreRows);
        Assert.Equal("1", page1.Rows[0][0]);
        Assert.Equal("10", page1.Rows[9][0]);

        QueryResult page2 = await session.FetchNextPageAsync(10);
        Assert.Equal(10, page2.Rows.Count);
        Assert.True(page2.WasTruncated);
        Assert.True(session.HasMoreRows);
        Assert.Equal("11", page2.Rows[0][0]);
        Assert.Equal("20", page2.Rows[9][0]);

        QueryResult page3 = await session.FetchNextPageAsync(10);
        Assert.Equal(5, page3.Rows.Count);
        Assert.False(page3.WasTruncated);
        Assert.False(session.HasMoreRows);
        Assert.Equal("21", page3.Rows[0][0]);
        Assert.Equal("25", page3.Rows[4][0]);

        // Connection must remain clean for a subsequent query immediately after pagination finishes.
        QueryResult followUp = await session.ExecuteAsync("SELECT 999", new QueryExecutionOptions());
        Assert.Equal("999", followUp.Rows[0][0]);
    }

    [Fact]
    public async Task TabSession_TracksTransactionBeginAbortAndRollback()
    {
        await using PostgresTabSession session = new(_profile!, _password);
        await session.ExecuteAsync("BEGIN", new QueryExecutionOptions());
        Assert.Equal(SessionTransactionState.InTransaction, session.TransactionState);

        await Assert.ThrowsAsync<PostgresException>(async () =>
            await session.ExecuteAsync("SELECT * FROM nonexistent_table_xyz", new QueryExecutionOptions()));
        Assert.Equal(SessionTransactionState.Aborted, session.TransactionState);

        await session.RollbackAsync();
        Assert.Equal(SessionTransactionState.Idle, session.TransactionState);

        QueryResult ok = await session.ExecuteAsync("SELECT 1", new QueryExecutionOptions());
        Assert.Equal("1", ok.Rows[0][0]);
    }

    [Fact]
    public async Task TabSession_ExplainAnalyzeReturnsParsedPlanTree()
    {
        await using PostgresTabSession session = new(_profile!, _password);
        MyDb.Core.Explain.ExplainPlanResult plan = await session.ExplainAsync(
            "SELECT id, email FROM users ORDER BY id",
            analyze: true);

        Assert.NotNull(plan.Root.NodeType);
        Assert.NotNull(plan.PlanningTimeMs);
        Assert.NotNull(plan.ExecutionTimeMs);
        string text = MyDb.Core.Explain.ExplainPlanParser.FormatAsTextTree(plan);
        Assert.Contains("Execution:", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SchemaIntrospector_DiscoversFunctionsEnumsSequencesTriggersAndPartitions()
    {
        await using PostgresQueryExecutor executor = new();
        await executor.ExecuteAsync(
            _profile!,
            """
            CREATE TYPE order_tier AS ENUM ('bronze', 'silver', 'gold');
            CREATE SEQUENCE invoice_num_seq AS BIGINT START 1000;
            CREATE FUNCTION double_val(x INT) RETURNS INT LANGUAGE sql AS $$ SELECT x * 2 $$;
            CREATE FUNCTION noop_trigger_fn() RETURNS TRIGGER LANGUAGE plpgsql AS $$ BEGIN RETURN NEW; END; $$;
            CREATE TRIGGER trg_users_noop BEFORE INSERT ON users FOR EACH ROW EXECUTE FUNCTION noop_trigger_fn();
            CREATE TABLE metrics_part (
                id INT NOT NULL,
                day DATE NOT NULL
            ) PARTITION BY RANGE (day);
            """,
            new QueryExecutionOptions(),
            passwordOverride: _password);

        PostgresSchemaIntrospector introspector = new(executor);
        MyDb.Schema.SchemaSnapshot snapshot = await introspector.IntrospectAsync(_profile!, _password);

        Assert.Contains(snapshot.GetEnumsInSchema("public"), e => e.Name == "order_tier" && e.Labels.Count == 3);
        Assert.Contains(snapshot.GetSequencesInSchema("public"), s => s.Name == "invoice_num_seq");
        Assert.Contains(snapshot.GetFunctionsInSchema("public"), f => f.Name == "double_val" && f.ReturnType == "integer");
        MyDb.Schema.TableInfo users = snapshot.FindTable("public", "users")!;
        Assert.Contains(snapshot.GetTriggersForTable(users), t => t.Name == "trg_users_noop" && t.Timing == "BEFORE");
        MyDb.Schema.TableInfo? part = snapshot.FindTable("public", "metrics_part");
        Assert.NotNull(part);
        Assert.Equal(MyDb.Schema.RelationKind.PartitionedTable, part!.Kind);
    }
}
