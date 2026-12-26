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
}
