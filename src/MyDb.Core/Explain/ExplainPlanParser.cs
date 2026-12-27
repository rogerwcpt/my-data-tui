using System.Globalization;
using System.Text;
using System.Text.Json;

namespace MyDb.Core.Explain;

public sealed record ExplainPlanNode
{
    public required string NodeType { get; init; }
    public string? RelationName { get; init; }
    public string? SchemaName { get; init; }
    public string? Alias { get; init; }
    public string? IndexName { get; init; }
    public string? JoinType { get; init; }
    public double StartupCost { get; init; }
    public double TotalCost { get; init; }
    public double PlanRows { get; init; }
    public double? ActualStartupTimeMs { get; init; }
    public double? ActualTotalTimeMs { get; init; }
    public double? ActualRows { get; init; }
    public long? ActualLoops { get; init; }
    public long? SharedHitBlocks { get; init; }
    public long? SharedReadBlocks { get; init; }
    public string? Filter { get; init; }
    public string? IndexCond { get; init; }
    public string? HashCond { get; init; }
    public string? JoinFilter { get; init; }
    public IReadOnlyList<ExplainPlanNode> Children { get; init; } = [];

    public string FormatHeader(double rootTotalCost, double? rootActualMs)
    {
        StringBuilder sb = new();
        sb.Append(NodeType);

        if (!string.IsNullOrEmpty(JoinType) && !NodeType.Contains(JoinType, StringComparison.OrdinalIgnoreCase))
        {
            sb.Append(CultureInfo.InvariantCulture, $" ({JoinType})");
        }

        if (!string.IsNullOrEmpty(RelationName))
        {
            string target = string.IsNullOrEmpty(SchemaName) ? RelationName : $"{SchemaName}.{RelationName}";
            sb.Append(CultureInfo.InvariantCulture, $" on {target}");
            if (!string.IsNullOrEmpty(Alias) && !Alias.Equals(RelationName, StringComparison.OrdinalIgnoreCase))
            {
                sb.Append(CultureInfo.InvariantCulture, $" {Alias}");
            }
        }

        if (!string.IsNullOrEmpty(IndexName))
        {
            sb.Append(CultureInfo.InvariantCulture, $" using {IndexName}");
        }

        if (ActualTotalTimeMs is double actualMs)
        {
            long loops = ActualLoops ?? 1;
            double totalMs = actualMs * loops;
            double pct = rootActualMs is > 0 ? Math.Min(100.0, (totalMs / rootActualMs.Value) * 100.0) : 0.0;
            sb.Append(CultureInfo.InvariantCulture, $"  [actual: {totalMs:F2} ms ({pct:F0}%), rows: {ActualRows ?? 0:F0}×{loops}]");
        }
        else
        {
            double pct = rootTotalCost > 0 ? Math.Min(100.0, (TotalCost / rootTotalCost) * 100.0) : 0.0;
            sb.Append(CultureInfo.InvariantCulture, $"  [cost: {StartupCost:F2}..{TotalCost:F2} ({pct:F0}%), est rows: {PlanRows:F0}]");
        }

        if (NodeType.Equals("Seq Scan", StringComparison.OrdinalIgnoreCase) && (ActualRows ?? PlanRows) >= 1000)
        {
            sb.Append("  ⚠ SEQ SCAN");
        }

        if (ActualRows is double act && PlanRows > 0 && (act / PlanRows >= 10.0 || PlanRows / Math.Max(1.0, act) >= 10.0))
        {
            sb.Append("  ⚠ ESTIMATE SKEW");
        }

        return sb.ToString();
    }

    public string FormatDetails()
    {
        StringBuilder sb = new();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Node:         {NodeType}");
        if (!string.IsNullOrEmpty(RelationName))
        {
            string target = string.IsNullOrEmpty(SchemaName) ? RelationName : $"{SchemaName}.{RelationName}";
            sb.AppendLine(CultureInfo.InvariantCulture, $"Relation:     {target}{(string.IsNullOrEmpty(Alias) ? "" : $" AS {Alias}")}");
        }

        if (!string.IsNullOrEmpty(IndexName))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Index:        {IndexName}");
        }

        sb.AppendLine(CultureInfo.InvariantCulture, $"Cost:         {StartupCost:F2} .. {TotalCost:F2}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Planned Rows: {PlanRows:F0}");

        if (ActualTotalTimeMs is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Actual Time:  {ActualStartupTimeMs ?? 0:F3} .. {ActualTotalTimeMs.Value:F3} ms (loops: {ActualLoops ?? 1})");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Actual Rows:  {ActualRows ?? 0:F0}");
        }

        if (SharedHitBlocks is not null || SharedReadBlocks is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Buffers:      shared hit={SharedHitBlocks ?? 0}, read={SharedReadBlocks ?? 0}");
        }

        if (!string.IsNullOrEmpty(IndexCond))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Index Cond:   {IndexCond}");
        }

        if (!string.IsNullOrEmpty(HashCond))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Hash Cond:    {HashCond}");
        }

        if (!string.IsNullOrEmpty(JoinFilter))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Join Filter:  {JoinFilter}");
        }

        if (!string.IsNullOrEmpty(Filter))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Filter:       {Filter}");
        }

        return sb.ToString().TrimEnd();
    }
}

public sealed record ExplainPlanResult(
    ExplainPlanNode Root,
    double? PlanningTimeMs,
    double? ExecutionTimeMs,
    string RawJson);

/// <summary>
/// Zero-reflection parser and tree formatter for PostgreSQL EXPLAIN (FORMAT JSON) output.
/// </summary>
public static class ExplainPlanParser
{
    public static ExplainPlanResult Parse(string rawJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawJson);

        using JsonDocument doc = JsonDocument.Parse(rawJson);
        JsonElement top = doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0
            ? doc.RootElement[0]
            : doc.RootElement;

        if (!top.TryGetProperty("Plan", out JsonElement planEl))
        {
            throw new FormatException("EXPLAIN JSON did not contain a top-level 'Plan' object.");
        }

        ExplainPlanNode root = ParseNode(planEl);
        double? planningMs = TryGetDouble(top, "Planning Time");
        double? executionMs = TryGetDouble(top, "Execution Time");

        return new ExplainPlanResult(root, planningMs, executionMs, rawJson);
    }

    public static string FormatAsTextTree(ExplainPlanResult plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        StringBuilder sb = new();
        if (plan.PlanningTimeMs is not null || plan.ExecutionTimeMs is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"Planning: {plan.PlanningTimeMs ?? 0:F2} ms | Execution: {plan.ExecutionTimeMs ?? 0:F2} ms");
            sb.AppendLine(new string('─', 64));
        }

        double rootCost = plan.Root.TotalCost;
        double? rootActual = plan.ExecutionTimeMs ?? plan.Root.ActualTotalTimeMs;
        AppendNode(sb, plan.Root, prefix: string.Empty, isLast: true, isRoot: true, rootCost, rootActual);
        return sb.ToString();
    }

    private static void AppendNode(
        StringBuilder sb,
        ExplainPlanNode node,
        string prefix,
        bool isLast,
        bool isRoot,
        double rootCost,
        double? rootActual)
    {
        string connector = isRoot ? "" : (isLast ? "└─ " : "├─ ");
        sb.AppendLine(CultureInfo.InvariantCulture, $"{prefix}{connector}{node.FormatHeader(rootCost, rootActual)}");

        string childPrefix = isRoot ? "" : prefix + (isLast ? "   " : "│  ");
        if (!string.IsNullOrEmpty(node.IndexCond))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"{childPrefix}   Index Cond: {node.IndexCond}");
        }

        if (!string.IsNullOrEmpty(node.HashCond))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"{childPrefix}   Hash Cond: {node.HashCond}");
        }

        if (!string.IsNullOrEmpty(node.Filter))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"{childPrefix}   Filter: {node.Filter}");
        }

        if (node.SharedHitBlocks is not null || node.SharedReadBlocks is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"{childPrefix}   Buffers: shared hit={node.SharedHitBlocks ?? 0} read={node.SharedReadBlocks ?? 0}");
        }

        for (int i = 0; i < node.Children.Count; i++)
        {
            AppendNode(sb, node.Children[i], childPrefix, i == node.Children.Count - 1, isRoot: false, rootCost, rootActual);
        }
    }

    private static ExplainPlanNode ParseNode(JsonElement el)
    {
        List<ExplainPlanNode> children = [];
        if (el.TryGetProperty("Plans", out JsonElement plansEl) && plansEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement childEl in plansEl.EnumerateArray())
            {
                children.Add(ParseNode(childEl));
            }
        }

        return new ExplainPlanNode
        {
            NodeType = TryGetString(el, "Node Type") ?? "Unknown",
            RelationName = TryGetString(el, "Relation Name"),
            SchemaName = TryGetString(el, "Schema"),
            Alias = TryGetString(el, "Alias"),
            IndexName = TryGetString(el, "Index Name"),
            JoinType = TryGetString(el, "Join Type"),
            StartupCost = TryGetDouble(el, "Startup Cost") ?? 0.0,
            TotalCost = TryGetDouble(el, "Total Cost") ?? 0.0,
            PlanRows = TryGetDouble(el, "Plan Rows") ?? 0.0,
            ActualStartupTimeMs = TryGetDouble(el, "Actual Startup Time"),
            ActualTotalTimeMs = TryGetDouble(el, "Actual Total Time"),
            ActualRows = TryGetDouble(el, "Actual Rows"),
            ActualLoops = TryGetInt64(el, "Actual Loops"),
            SharedHitBlocks = TryGetInt64(el, "Shared Hit Blocks"),
            SharedReadBlocks = TryGetInt64(el, "Shared Read Blocks"),
            Filter = TryGetString(el, "Filter"),
            IndexCond = TryGetString(el, "Index Cond"),
            HashCond = TryGetString(el, "Hash Cond"),
            JoinFilter = TryGetString(el, "Join Filter"),
            Children = children,
        };
    }

    private static string? TryGetString(JsonElement el, string name)
        => el.TryGetProperty(name, out JsonElement p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static double? TryGetDouble(JsonElement el, string name)
        => el.TryGetProperty(name, out JsonElement p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : null;

    private static long? TryGetInt64(JsonElement el, string name)
        => el.TryGetProperty(name, out JsonElement p) && p.ValueKind == JsonValueKind.Number ? p.GetInt64() : null;
}
