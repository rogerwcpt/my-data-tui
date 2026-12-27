using MyDb.Core.Models;
using MyDb.Postgres;
using Npgsql;
using Xunit;

namespace MyDb.Postgres.Tests;

public sealed class ConnectionAndFormattingTests
{
    [Fact]
    public void ConnectionStringFactory_AppliesProfileOptionsAndEnvPassword()
    {
        ConnectionProfile profile = new()
        {
            Name = "prod",
            Host = "db.internal",
            Port = 6432,
            Database = "orders_db",
            Username = "svc_ro",
            SslMode = "Require",
            PasswordEnv = "TEST_DB_PW",
            DisablePooling = true,
            NoResetOnClose = true,
            ReadOnly = true,
        };

        string cs = ConnectionStringFactory.Build(profile, getEnv: k => k == "TEST_DB_PW" ? "s3cr3t" : null);
        NpgsqlConnectionStringBuilder parsed = new(cs);

        Assert.Equal("db.internal", parsed.Host);
        Assert.Equal(6432, parsed.Port);
        Assert.Equal("orders_db", parsed.Database);
        Assert.Equal("svc_ro", parsed.Username);
        Assert.Equal("s3cr3t", parsed.Password);
        Assert.Equal(SslMode.Require, parsed.SslMode);
        Assert.False(parsed.Pooling);
        Assert.True(parsed.NoResetOnClose);
        Assert.Equal("mydb", parsed.ApplicationName);
    }

    [Fact]
    public void PostgresValueFormatter_FormatsSpecialTypes()
    {
        Assert.Null(PostgresValueFormatter.FormatValue(null));
        Assert.Null(PostgresValueFormatter.FormatValue(DBNull.Value));
        Assert.Equal("true", PostgresValueFormatter.FormatValue(true));
        Assert.Equal("\\xdeadbeef", PostgresValueFormatter.FormatValue(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }));
        Assert.Equal("{1,2,3}", PostgresValueFormatter.FormatValue(new[] { 1, 2, 3 }));
        Assert.Equal("{\"a,b\",NULL,c}", PostgresValueFormatter.FormatValue(new string?[] { "a,b", null, "c" }));
        Assert.Equal("2026-12-26", PostgresValueFormatter.FormatValue(new DateOnly(2026, 12, 26)));
    }

    [Fact]
    public void PostgresTabSession_TracksManualTransactionTransitions()
    {
        SessionTransactionState s = SessionTransactionState.Idle;
        s = PostgresTabSession.ComputeNextTransactionState(s, "-- open tx\nBEGIN;");
        Assert.Equal(SessionTransactionState.InTransaction, s);

        s = PostgresTabSession.ComputeNextTransactionState(s, "ROLLBACK TO SAVEPOINT sp1;");
        Assert.Equal(SessionTransactionState.InTransaction, s);

        s = PostgresTabSession.ComputeNextTransactionState(s, "COMMIT;");
        Assert.Equal(SessionTransactionState.Idle, s);

        s = PostgresTabSession.ComputeNextTransactionState(s, "START TRANSACTION");
        Assert.Equal(SessionTransactionState.InTransaction, s);

        s = PostgresTabSession.ComputeNextTransactionState(s, "ROLLBACK;");
        Assert.Equal(SessionTransactionState.Idle, s);
    }
}
