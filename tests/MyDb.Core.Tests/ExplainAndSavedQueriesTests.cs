using MyDb.Core.Config;
using MyDb.Core.Explain;
using Xunit;

namespace MyDb.Core.Tests;

public sealed class ExplainAndSavedQueriesTests
{
    [Fact]
    public void ExplainPlanParser_ParsesAnalyzeBuffersTreeAndFlagsWarnings()
    {
        const string json = """
        [
          {
            "Plan": {
              "Node Type": "Hash Join",
              "Join Type": "Inner",
              "Startup Cost": 1.10,
              "Total Cost": 42.50,
              "Plan Rows": 10,
              "Actual Startup Time": 0.120,
              "Actual Total Time": 4.800,
              "Actual Rows": 500,
              "Actual Loops": 1,
              "Hash Cond": "(o.user_id = u.id)",
              "Shared Hit Blocks": 12,
              "Shared Read Blocks": 2,
              "Plans": [
                {
                  "Node Type": "Seq Scan",
                  "Relation Name": "orders",
                  "Schema": "public",
                  "Alias": "o",
                  "Startup Cost": 0.00,
                  "Total Cost": 30.00,
                  "Plan Rows": 1500,
                  "Actual Startup Time": 0.010,
                  "Actual Total Time": 2.400,
                  "Actual Rows": 1500,
                  "Actual Loops": 1,
                  "Filter": "(total_cents > 0)"
                },
                {
                  "Node Type": "Index Scan",
                  "Relation Name": "users",
                  "Schema": "public",
                  "Alias": "u",
                  "Index Name": "users_pkey",
                  "Startup Cost": 0.15,
                  "Total Cost": 8.17,
                  "Plan Rows": 100,
                  "Actual Startup Time": 0.020,
                  "Actual Total Time": 0.500,
                  "Actual Rows": 100,
                  "Actual Loops": 1,
                  "Index Cond": "(id > 0)"
                }
              ]
            },
            "Planning Time": 0.35,
            "Execution Time": 5.10
          }
        ]
        """;

        ExplainPlanResult plan = ExplainPlanParser.Parse(json);

        Assert.Equal("Hash Join", plan.Root.NodeType);
        Assert.Equal(2, plan.Root.Children.Count);
        Assert.Equal(0.35, plan.PlanningTimeMs);
        Assert.Equal(5.10, plan.ExecutionTimeMs);
        Assert.Equal(12, plan.Root.SharedHitBlocks);

        string textTree = ExplainPlanParser.FormatAsTextTree(plan);
        Assert.Contains("Hash Join (Inner)", textTree, StringComparison.Ordinal);
        Assert.Contains("ESTIMATE SKEW", textTree, StringComparison.Ordinal);
        Assert.Contains("SEQ SCAN", textTree, StringComparison.Ordinal);
        Assert.Contains("users_pkey", textTree, StringComparison.Ordinal);
        Assert.Contains("Planning: 0.35 ms | Execution: 5.10 ms", textTree, StringComparison.Ordinal);

        string details = plan.Root.FormatDetails();
        Assert.Contains("Hash Cond:    (o.user_id = u.id)", details, StringComparison.Ordinal);
        Assert.Contains("shared hit=12, read=2", details, StringComparison.Ordinal);
    }

    [Fact]
    public void SavedQueryStore_SavesListsFiltersReadsDeletesAndBlocksTraversal()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"mydb-queries-{Guid.NewGuid():N}");
        try
        {
            SavedQueryStore store = new(tempDir);
            SavedQueryFile f1 = store.Save("reports/daily-revenue", "SELECT sum(total_cents) FROM orders;");
            SavedQueryFile f2 = store.Save("users-lookup.sql", "SELECT * FROM users LIMIT 10;");

            Assert.Equal("reports/daily-revenue.sql", f1.RelativePath);
            Assert.Equal("SELECT sum(total_cents) FROM orders;", store.Read(f1));

            IReadOnlyList<SavedQueryFile> all = store.List();
            Assert.Equal(2, all.Count);

            IReadOnlyList<SavedQueryFile> filtered = store.List("revenue");
            Assert.Single(filtered);
            Assert.Equal("reports/daily-revenue", filtered[0].Name);

            store.Delete(f2);
            Assert.Single(store.List());

            Assert.Throws<InvalidOperationException>(() => store.Save("../escape.sql", "SELECT 1;"));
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
