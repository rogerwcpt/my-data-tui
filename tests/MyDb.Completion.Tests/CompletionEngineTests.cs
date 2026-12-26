using System.Diagnostics;
using MyDb.Schema;
using Xunit;

namespace MyDb.Completion.Tests;

public sealed class CompletionEngineTests
{
    private readonly SchemaSnapshot _schema = TestSchemaFactory.CreateEcommerceSchema();

    // --- 1. FK-aware JOIN completion fixtures ---

    [Fact]
    public void Join_AfterFromUsers_RanksInboundFkOrdersFirst()
    {
        const string sql = "SELECT * FROM users u JOIN ";
        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, sql.Length, _schema);

        Assert.NotEmpty(items);
        Assert.Equal(CompletionItemKind.JoinSnippet, items[0].Kind);
        Assert.Contains(items.Take(2), i => i.InsertText == "orders o ON o.user_id = u.id");
    }

    [Fact]
    public void Join_AfterFromOrders_RanksOutboundAndInboundFksFirst()
    {
        const string sql = "SELECT * FROM orders o JOIN ";
        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, sql.Length, _schema);

        Assert.Contains(items.Take(4), i => i.InsertText == "users u ON u.id = o.user_id");
        Assert.Contains(items.Take(4), i => i.InsertText == "order_items oi ON oi.order_id = o.id");
    }

    [Fact]
    public void Join_LeftOuterJoinWithPartialPrefix_FiltersAndCompletesFkSnippet()
    {
        const string sql = "SELECT * FROM orders o LEFT OUTER JOIN oi";
        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, sql.Length, _schema);

        Assert.NotEmpty(items);
        Assert.Equal("order_items oi ON oi.order_id = o.id", items[0].InsertText);
        Assert.Equal(sql.Length - 2, items[0].ReplaceStart);
        Assert.Equal(2, items[0].ReplaceLength);
    }

    [Fact]
    public void Join_ThreeTableChain_SuggestsNextHopFk()
    {
        const string sql = """
            SELECT *
            FROM users u
            JOIN orders o ON o.user_id = u.id
            JOIN 
            """;

        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, sql.Length, _schema);

        Assert.Contains(items.Take(4), i => i.InsertText == "order_items oi ON oi.order_id = o.id");
    }

    [Fact]
    public void Join_FourTableChain_ReachesProductsFromOrderItems()
    {
        const string sql = """
            SELECT *
            FROM users u
            JOIN orders o ON o.user_id = u.id
            JOIN order_items oi ON oi.order_id = o.id
            JOIN 
            """;

        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, sql.Length, _schema);

        Assert.Contains(items.Take(5), i => i.InsertText == "products p ON p.id = oi.product_id");
    }

    [Fact]
    public void Join_CompositeForeignKey_EmitsAndCondition()
    {
        const string sql = "SELECT * FROM tenants t JOIN ";
        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, sql.Length, _schema);

        Assert.NotEmpty(items);
        Assert.Equal(
            "tenant_invoice_lines til ON til.tenant_id = t.tenant_id AND til.invoice_id = t.invoice_id",
            items[0].InsertText);
    }

    [Fact]
    public void Join_SelfReferencingForeignKey_AvoidsAliasCollision()
    {
        const string sql = "SELECT * FROM employees e JOIN ";
        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, sql.Length, _schema);

        Assert.NotEmpty(items);
        Assert.Contains(items.Take(3), i => i.InsertText.StartsWith("employees e2 ON ", StringComparison.Ordinal));
    }

    [Fact]
    public void Join_CrossSchemaFk_QualifiesNonPublicSchema()
    {
        const string sql = "SELECT * FROM users u JOIN ev";
        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, sql.Length, _schema);

        Assert.NotEmpty(items);
        Assert.Equal("analytics.events e ON e.user_id = u.id", items[0].InsertText);
    }

    [Fact]
    public void Join_ImplicitNamingHeuristic_SuggestsCustomersWhenNoExplicitFk()
    {
        const string sql = "SELECT * FROM orders o JOIN cust";
        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, sql.Length, _schema);

        Assert.NotEmpty(items);
        Assert.Equal("customers c ON c.id = o.customer_id", items[0].InsertText);
        Assert.Contains("Implicit", items[0].Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Join_ImplicitPluralIesHeuristic_SuggestsCategoriesForProduct()
    {
        const string sql = "SELECT * FROM products p JOIN cat";
        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, sql.Length, _schema);

        Assert.NotEmpty(items);
        Assert.Equal("categories c ON c.id = p.category_id", items[0].InsertText);
    }

    [Fact]
    public void Join_ExplicitFkRanksAboveImplicitNamingHeuristic()
    {
        const string sql = "SELECT * FROM orders o JOIN ";
        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, sql.Length, _schema);

        int fkIndex = items.ToList().FindIndex(i => i.InsertText == "users u ON u.id = o.user_id");
        int implicitIndex = items.ToList().FindIndex(i => i.InsertText == "customers c ON c.id = o.customer_id");

        Assert.True(fkIndex >= 0);
        Assert.True(implicitIndex > fkIndex);
    }

    [Fact]
    public void Join_HistoryPairBoost_RaisesRecentlyJoinedTable()
    {
        const string sql = "SELECT * FROM users u JOIN ";
        IReadOnlyDictionary<(string, string), int> historyPairs = SqlScopeAnalyzer.ExtractJoinedTablePairs(
        [
            "SELECT * FROM users JOIN analytics.events ON events.user_id = users.id",
            "SELECT * FROM users JOIN analytics.events ON events.user_id = users.id",
            "SELECT * FROM users JOIN analytics.events ON events.user_id = users.id",
        ]);

        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(
            sql,
            sql.Length,
            _schema,
            new CompletionOptions { RecentJoinPairs = historyPairs });

        Assert.NotEmpty(items);
        Assert.Equal("analytics.events e ON e.user_id = u.id", items[0].InsertText);
    }

    [Fact]
    public void Join_WithoutExplicitAlias_UsesTableNameInOnClause()
    {
        const string sql = "SELECT * FROM users JOIN ord";
        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, sql.Length, _schema);

        Assert.NotEmpty(items);
        Assert.Equal("orders o ON o.user_id = users.id", items[0].InsertText);
    }

    // --- 2. ON clause fixtures ---

    [Fact]
    public void OnClause_ExplicitFkConditionRankedFirst()
    {
        const string sql = "SELECT * FROM users u JOIN orders o ON ";
        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, sql.Length, _schema);

        Assert.NotEmpty(items);
        Assert.Equal(CompletionItemKind.OnCondition, items[0].Kind);
        Assert.Equal("o.user_id = u.id", items[0].InsertText);
    }

    [Fact]
    public void OnClause_ReverseDirectionFkConditionRankedFirst()
    {
        const string sql = "SELECT * FROM orders o JOIN users u ON ";
        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, sql.Length, _schema);

        Assert.NotEmpty(items);
        Assert.Equal("u.id = o.user_id", items[0].InsertText);
    }

    [Fact]
    public void OnClause_CompositeFkConditionRankedFirst()
    {
        const string sql = "SELECT * FROM tenants t JOIN tenant_invoice_lines til ON ";
        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, sql.Length, _schema);

        Assert.NotEmpty(items);
        Assert.Equal("til.tenant_id = t.tenant_id AND til.invoice_id = t.invoice_id", items[0].InsertText);
    }

    [Fact]
    public void OnClause_ImplicitNamingFallbackCondition()
    {
        const string sql = "SELECT * FROM orders o JOIN customers c ON ";
        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, sql.Length, _schema);

        Assert.NotEmpty(items);
        Assert.Equal("c.id = o.customer_id", items[0].InsertText);
    }

    [Fact]
    public void OnClause_AfterEqualsDot_BoostsMatchingFkColumn()
    {
        const string sql = "SELECT * FROM users u JOIN orders o ON o.user_id = u.";
        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, sql.Length, _schema);

        Assert.NotEmpty(items);
        Assert.Equal("id", items[0].Label);
    }

    // --- 3. Mid-SELECT, dot-qualifier, incomplete SQL fixtures ---

    [Fact]
    public void MidSelect_DotOnAliasDeclaredBelow_CompletesColumns()
    {
        const string sql = "SELECT u.\nFROM users u\nJOIN ";
        int cursor = sql.IndexOf("u.", StringComparison.Ordinal) + 2;

        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, cursor, _schema);

        Assert.Contains(items, i => i.Label == "id" && i.Detail.Contains("PK", StringComparison.Ordinal));
        Assert.Contains(items, i => i.Label == "email");
        Assert.Contains(items, i => i.Label == "full_name");
    }

    [Fact]
    public void MidSelect_FuzzyDotOnAlias_MatchesEmailForEm()
    {
        const string sql = "SELECT u.em\nFROM users u";
        int cursor = sql.IndexOf("u.em", StringComparison.Ordinal) + 4;

        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, cursor, _schema);

        Assert.NotEmpty(items);
        Assert.Equal("email", items[0].Label);
        Assert.Equal(cursor - 2, items[0].ReplaceStart);
        Assert.Equal(2, items[0].ReplaceLength);
    }

    [Fact]
    public void MidSelect_DuplicateTableAliases_ResolvesBothIndependentAliases()
    {
        const string sql = "SELECT m.na\nFROM employees e\nJOIN employees m ON e.manager_id = m.id";
        int cursor = sql.IndexOf("m.na", StringComparison.Ordinal) + 4;

        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, cursor, _schema);

        Assert.NotEmpty(items);
        Assert.Equal("name", items[0].Label);
    }

    [Fact]
    public void MidSelect_SingleTableInScope_SuggestsUnqualifiedColumns()
    {
        const string sql = "SELECT em FROM users";
        int cursor = sql.IndexOf("em", StringComparison.Ordinal) + 2;

        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, cursor, _schema);

        Assert.Contains(items, i => i.InsertText == "email" && i.Kind == CompletionItemKind.Column);
    }

    [Fact]
    public void MidSelect_MultipleTablesInScope_QualifiesColumnsWithAlias()
    {
        const string sql = "SELECT tot FROM users u JOIN orders o ON o.user_id = u.id";
        int cursor = sql.IndexOf("tot", StringComparison.Ordinal) + 3;

        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, cursor, _schema);

        Assert.Contains(items, i => i.InsertText == "o.total_cents");
    }

    [Fact]
    public void SchemaDot_CompletesTablesInNonPublicSchema()
    {
        const string sql = "SELECT * FROM analytics.";
        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, sql.Length, _schema);

        Assert.Contains(items, i => i.Label == "events" && i.Kind == CompletionItemKind.Table);
        Assert.Contains(items, i => i.Label == "sessions" && i.Kind == CompletionItemKind.Table);
        Assert.DoesNotContain(items, i => i.Label == "users");
    }

    [Fact]
    public void FromClause_IncludesTablesViewsAndSchemas()
    {
        const string sql = "SELECT * FROM act";
        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, sql.Length, _schema);

        Assert.Contains(items, i => i.Label == "active_users_view" && i.Kind == CompletionItemKind.View);
    }

    // --- 4. Multi-CTE fixtures ---

    [Fact]
    public void MultiCte_ExplicitColumnsAndInferredProjections_CompleteOnAliasDot()
    {
        const string sql = """
            WITH active_users AS (
                SELECT u.id, u.email AS user_email
                FROM users u
            ),
            recent_orders (order_id, buyer_id, grand_total) AS (
                SELECT id, user_id, total_cents FROM orders
            )
            SELECT au., ro.
            FROM active_users au
            JOIN recent_orders ro ON ro.buyer_id = au.id
            """;

        int auCursor = sql.IndexOf("au.", StringComparison.Ordinal) + 3;
        IReadOnlyList<CompletionItem> auItems = SqlCompletionEngine.Complete(sql, auCursor, _schema);
        Assert.Contains(auItems, i => i.Label == "id");
        Assert.Contains(auItems, i => i.Label == "user_email");

        int roCursor = sql.IndexOf("ro.", StringComparison.Ordinal) + 3;
        IReadOnlyList<CompletionItem> roItems = SqlCompletionEngine.Complete(sql, roCursor, _schema);
        Assert.Contains(roItems, i => i.Label == "order_id");
        Assert.Contains(roItems, i => i.Label == "buyer_id");
        Assert.Contains(roItems, i => i.Label == "grand_total");
    }

    [Fact]
    public void Cte_SelectStarExpandsUnderlyingTableColumns()
    {
        const string sql = """
            WITH all_users AS (SELECT * FROM users)
            SELECT a.
            FROM all_users a
            """;

        int cursor = sql.IndexOf("a.", StringComparison.Ordinal) + 2;
        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, cursor, _schema);

        Assert.Contains(items, i => i.Label == "email");
        Assert.Contains(items, i => i.Label == "created_at");
    }

    [Fact]
    public void Cte_SuggestedInFromAndJoinClauses()
    {
        const string sql = "WITH vip_users AS (SELECT id FROM users) SELECT * FROM vip";
        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, sql.Length, _schema);

        Assert.NotEmpty(items);
        Assert.Equal("vip_users", items[0].Label);
        Assert.Equal(CompletionItemKind.Cte, items[0].Kind);
    }

    // --- 5. Multi-statement, comments, literals, and clause matrix (25+ parameterized fixtures) ---

    [Theory]
    [InlineData("SELECT * FROM users u WHERE u.", "email")]
    [InlineData("SELECT * FROM users u GROUP BY u.", "created_at")]
    [InlineData("SELECT * FROM users u ORDER BY u.", "full_name")]
    [InlineData("SELECT * FROM users u HAVING count(*) > 0 AND u.", "id")]
    [InlineData("UPDATE orders o SET ", "total_cents")]
    [InlineData("DELETE FROM orders o WHERE o.", "status")]
    [InlineData("INSERT INTO ", "orders")]
    [InlineData("SELECT 1; SELECT u. FROM users u", "email")]
    [InlineData("SELECT $$ignored;$$; SELECT o. FROM orders o", "total_cents")]
    [InlineData("SELECT * FROM \"users\" u WHERE u.", "email")]
    [InlineData("SELECT * FROM public.users AS u WHERE u.", "email")]
    [InlineData("SELECT * FROM users u, orders o WHERE o.", "user_id")]
    [InlineData("SELECT * FROM analytics.events e WHERE e.", "payload")]
    [InlineData("SELECT * FROM orders o RIGHT JOIN ", "users u ON u.id = o.user_id")]
    [InlineData("SELECT * FROM orders o INNER JOIN ", "users u ON u.id = o.user_id")]
    [InlineData("SELECT * FROM orders o FULL OUTER JOIN ", "users u ON u.id = o.user_id")]
    [InlineData("SELECT * FROM products p JOIN ", "order_items oi ON oi.product_id = p.id")]
    [InlineData("SELECT * FROM order_items oi JOIN ", "products p ON p.id = oi.product_id")]
    [InlineData("SELECT * FROM order_items oi JOIN ", "orders o ON o.id = oi.order_id")]
    [InlineData("SELECT * FROM users u WHERE ", "email")]
    [InlineData("SELECT * FROM users u ORDER BY ", "created_at")]
    [InlineData("SELECT * FROM ", "users")]
    [InlineData("UPDATE ", "orders")]
    [InlineData("DELETE FROM ", "orders")]
    [InlineData("", "SELECT")]
    public void CompletionMatrix_ProducesExpectedCandidate(string sql, string expectedInsertOrLabel)
    {
        int cursor = sql.Contains("u. ", StringComparison.Ordinal)
            ? sql.IndexOf("u. ", StringComparison.Ordinal) + 2
            : sql.Contains("o. ", StringComparison.Ordinal)
                ? sql.IndexOf("o. ", StringComparison.Ordinal) + 2
                : sql.Length;

        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, cursor, _schema);
        Assert.Contains(items, i => i.InsertText == expectedInsertOrLabel || i.Label == expectedInsertOrLabel);
    }

    [Theory]
    [InlineData("SELECT 'users u JOIN ", 21)]
    [InlineData("SELECT * FROM users -- u.", 25)]
    [InlineData("SELECT /* u. */ * FROM users", 12)]
    [InlineData("SELECT $$u. $$ FROM users", 11)]
    public void CursorInsideLiteralOrComment_ReturnsEmpty(string sql, int cursor)
    {
        IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(sql, cursor, _schema);
        Assert.Empty(items);
    }

    // --- 6. Performance benchmark on a 200-table snapshot (< 5 ms) ---

    [Fact]
    public void Performance_200TableSnapshot_CompletesUnder5Ms()
    {
        SchemaSnapshot large = TestSchemaFactory.CreateLargeSchema(200);
        const string joinSql = "SELECT * FROM entity_050 e50 JOIN ";
        const string colSql = "SELECT e50. FROM entity_050 e50 JOIN entity_049 e49 ON e49.id = e50.parent_id";
        int colCursor = colSql.IndexOf("e50.", StringComparison.Ordinal) + 4;

        // Warm up JIT
        _ = SqlCompletionEngine.Complete(joinSql, joinSql.Length, large);
        _ = SqlCompletionEngine.Complete(colSql, colCursor, large);

        const int iterations = 20;
        Stopwatch sw = Stopwatch.StartNew();
        for (int i = 0; i < iterations; i++)
        {
            IReadOnlyList<CompletionItem> joinRes = SqlCompletionEngine.Complete(joinSql, joinSql.Length, large);
            Assert.Contains(joinRes.Take(3), r => r.InsertText.Contains("entity_049", StringComparison.Ordinal));
            IReadOnlyList<CompletionItem> colRes = SqlCompletionEngine.Complete(colSql, colCursor, large);
            Assert.Contains(colRes, r => r.Label == "metadata");
        }

        sw.Stop();
        double avgMsPerInvocation = sw.Elapsed.TotalMilliseconds / (iterations * 2.0);
        Assert.True(avgMsPerInvocation < 5.0, $"Expected < 5 ms per completion on 200-table schema, actual: {avgMsPerInvocation:F2} ms");
    }
}
