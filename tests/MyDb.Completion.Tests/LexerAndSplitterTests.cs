using Xunit;

namespace MyDb.Completion.Tests;

public sealed class LexerAndSplitterTests
{
    [Fact]
    public void Lexer_HandlesDollarQuotedBodyAndTypeCasts()
    {
        const string sql = "SELECT $fn$BEGIN RETURN 'a;b'; END;$fn$::text AS body;";
        IReadOnlyList<SqlToken> tokens = SqlLexer.Tokenize(sql);

        Assert.Contains(tokens, t => t.Kind == SqlTokenKind.DollarQuotedString && t.Text.StartsWith("$fn$", StringComparison.Ordinal));
        Assert.Contains(tokens, t => t.Kind == SqlTokenKind.TypeCast && t.Text == "::");
    }

    [Fact]
    public void Lexer_HandlesNestedBlockComments()
    {
        const string sql = "SELECT /* outer /* inner ; */ still comment */ id FROM users";
        IReadOnlyList<SqlToken> tokens = SqlLexer.Tokenize(sql);

        Assert.Equal(["SELECT", "id", "FROM", "users"], tokens.Select(t => t.Text).ToArray());
    }

    [Fact]
    public void Splitter_DoesNotSplitInsideDollarQuotesStringsOrComments()
    {
        const string sql = """
            CREATE FUNCTION demo() RETURNS void LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM 1;
                PERFORM 'hello; world';
            END;
            $$;
            -- trailing comment; not a split
            SELECT 'a;b' AS s;
            SELECT 2
            """;

        IReadOnlyList<SqlStatementSpan> stmts = SqlStatementSplitter.Split(sql);

        Assert.Equal(3, stmts.Count);
        Assert.StartsWith("CREATE FUNCTION", stmts[0].Text, StringComparison.Ordinal);
        Assert.EndsWith("$$", stmts[0].Text, StringComparison.Ordinal);
        Assert.Contains("SELECT 'a;b'", stmts[1].Text, StringComparison.Ordinal);
        Assert.Equal("SELECT 2", stmts[2].Text);
    }

    [Fact]
    public void Splitter_GetStatementAtCursor_ReturnsExactStatement()
    {
        const string sql = "SELECT 1;\nSELECT id FROM users;\nSELECT 3;";
        int offsetInSecond = sql.IndexOf("users", StringComparison.Ordinal) + 2;

        SqlStatementSpan? span = SqlStatementSplitter.GetStatementAtCursor(sql, offsetInSecond);

        Assert.NotNull(span);
        Assert.Equal("SELECT id FROM users", span!.Text);
    }

    [Theory]
    [InlineData("users", "u")]
    [InlineData("order_items", "oi")]
    [InlineData("tenant_invoice_lines", "til")]
    [InlineData("OrderItems", "oi")]
    public void AliasGenerator_ProducesConciseAliases(string table, string expected)
    {
        string alias = AliasGenerator.Generate(table, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(expected, alias);
    }

    [Fact]
    public void AliasGenerator_AvoidsCollisionsAndKeywords()
    {
        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase) { "u", "u2" };
        Assert.Equal("u3", AliasGenerator.Generate("users", used));

        // "order_notes" -> "on" is a SQL keyword, must avoid "on"
        string nonKeyword = AliasGenerator.Generate("order_notes", new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        Assert.NotEqual("on", nonKeyword, StringComparer.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("email", "em")]
    [InlineData("order_items", "oi")]
    [InlineData("user_id", "uid")]
    [InlineData("created_at", "cat")]
    public void FuzzyMatcher_MatchesSubsequencesAndInitials(string candidate, string query)
    {
        Assert.NotNull(FuzzyMatcher.Score(candidate, query));
    }

    [Fact]
    public void FuzzyMatcher_PrefersExactOverPrefixOverSubsequence()
    {
        int exact = FuzzyMatcher.Score("id", "id")!.Value;
        int prefix = FuzzyMatcher.Score("identity", "id")!.Value;
        int subseq = FuzzyMatcher.Score("user_id", "id")!.Value;

        Assert.True(exact > prefix);
        Assert.True(prefix > subseq);
    }
}
