using MyDb.Core.Safety;
using Xunit;

namespace MyDb.Core.Tests;

public sealed class SqlSafetyClassifierTests
{
    [Theory]
    [InlineData("SELECT * FROM users")]
    [InlineData("  -- comment\n  SELECT id FROM orders WHERE total > 0;")]
    [InlineData("/* UPDATE users SET active = false */ SELECT 1")]
    [InlineData("SELECT 'DELETE FROM users' AS text")]
    [InlineData("SELECT $$DROP TABLE users$$ AS script")]
    [InlineData("SELECT $tag$TRUNCATE users$tag$ AS script")]
    [InlineData("SHOW search_path")]
    [InlineData("EXPLAIN SELECT * FROM users")]
    [InlineData("WITH active AS (SELECT * FROM users WHERE active) SELECT * FROM active")]
    public void Classify_ReadOnlyStatements_ReturnReadOnly(string sql)
    {
        SqlSafetyAssessment result = SqlSafetyClassifier.Classify(sql);
        Assert.Equal(SqlRiskLevel.ReadOnly, result.RiskLevel);
        Assert.True(result.IsReadOnly);
    }

    [Theory]
    [InlineData("INSERT INTO users (email) VALUES ('a@b.com')")]
    [InlineData("UPDATE users SET active = false WHERE id = 42")]
    [InlineData("DELETE FROM sessions WHERE expired_at < now()")]
    [InlineData("CREATE TABLE temp_items (id int)")]
    [InlineData("WITH d AS (DELETE FROM sessions WHERE id = 1 RETURNING *) SELECT * FROM d")]
    [InlineData("EXPLAIN ANALYZE INSERT INTO logs VALUES (1)")]
    public void Classify_ScopedWrites_ReturnWrite(string sql)
    {
        SqlSafetyAssessment result = SqlSafetyClassifier.Classify(sql);
        Assert.Equal(SqlRiskLevel.Write, result.RiskLevel);
        Assert.True(result.IsWrite);
        Assert.False(result.IsDestructive);
    }

    [Theory]
    [InlineData("UPDATE users SET active = false")]
    [InlineData("UPDATE users SET note = 'WHERE id = 1'")]
    [InlineData("DELETE FROM users")]
    [InlineData("DELETE FROM users; -- WHERE id = 1")]
    [InlineData("TRUNCATE TABLE audit_logs")]
    [InlineData("DROP TABLE users")]
    [InlineData("WITH x AS (SELECT 1) DELETE FROM users")]
    [InlineData("SELECT 1; DELETE FROM users;")]
    public void Classify_UnscopedOrDestructiveStatements_ReturnDestructive(string sql)
    {
        SqlSafetyAssessment result = SqlSafetyClassifier.Classify(sql);
        Assert.Equal(SqlRiskLevel.Destructive, result.RiskLevel);
        Assert.True(result.IsDestructive);
        Assert.NotNull(result.Reason);
    }
}
