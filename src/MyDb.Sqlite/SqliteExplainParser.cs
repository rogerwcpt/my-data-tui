using System.Text;
using System.Text.Json;
using MyDb.Core.Explain;

namespace MyDb.Sqlite;

/// <summary>
/// Converts SQLite EXPLAIN QUERY PLAN rows (id, parent, notused, detail) into the shared ExplainPlanResult tree.
/// </summary>
public static class SqliteExplainParser
{
    public sealed record RawPlanRow(int Id, int ParentId, string Detail);

    public static ExplainPlanResult Parse(IReadOnlyList<RawPlanRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        Dictionary<int, List<RawPlanRow>> childrenByParent = [];
        foreach (RawPlanRow row in rows)
        {
            if (!childrenByParent.TryGetValue(row.ParentId, out List<RawPlanRow>? list))
            {
                list = [];
                childrenByParent[row.ParentId] = list;
            }

            list.Add(row);
        }

        List<ExplainPlanNode> topNodes = BuildChildren(0, childrenByParent);
        ExplainPlanNode root = topNodes.Count == 1
            ? topNodes[0]
            : new ExplainPlanNode
            {
                NodeType = "QUERY PLAN",
                Children = topNodes,
            };

        string rawJson = SerializeRawJson(rows);
        return new ExplainPlanResult(root, PlanningTimeMs: null, ExecutionTimeMs: null, RawJson: rawJson);
    }

    private static List<ExplainPlanNode> BuildChildren(int parentId, Dictionary<int, List<RawPlanRow>> map)
    {
        if (!map.TryGetValue(parentId, out List<RawPlanRow>? rawChildren))
        {
            return [];
        }

        List<ExplainPlanNode> result = new(rawChildren.Count);
        foreach (RawPlanRow row in rawChildren)
        {
            (string nodeType, string? relation, string? indexName, string? filter) = ParseDetail(row.Detail);
            result.Add(new ExplainPlanNode
            {
                NodeType = nodeType,
                RelationName = relation,
                IndexName = indexName,
                Filter = filter,
                Children = BuildChildren(row.Id, map),
            });
        }

        return result;
    }

    private static (string NodeType, string? Relation, string? IndexName, string? Filter) ParseDetail(string detail)
    {
        string trimmed = detail.Trim();

        // Common SQLite formats:
        // "SCAN users" / "SCAN orders AS o"
        // "SEARCH users USING INTEGER PRIMARY KEY (rowid=?)"
        // "SEARCH orders USING INDEX idx_orders_user (user_id=?)"
        // "SEARCH orders USING COVERING INDEX idx_orders_user (user_id=?)"
        string nodeType = trimmed;
        string? relation = null;
        string? indexName = null;
        string? filter = null;

        int usingIdx = trimmed.IndexOf(" USING ", StringComparison.OrdinalIgnoreCase);
        if (trimmed.StartsWith("SCAN ", StringComparison.OrdinalIgnoreCase))
        {
            nodeType = "Seq Scan";
            string rest = usingIdx > 0 ? trimmed[5..usingIdx].Trim() : trimmed[5..].Trim();
            relation = ExtractFirstWord(rest);
            if (usingIdx > 0)
            {
                string afterUsing = trimmed[(usingIdx + 7)..].Trim();
                ExtractIndexAndCond(afterUsing, out indexName, out filter);
                if (!string.IsNullOrEmpty(indexName))
                {
                    nodeType = "Index Scan";
                }
            }
        }
        else if (trimmed.StartsWith("SEARCH ", StringComparison.OrdinalIgnoreCase))
        {
            nodeType = "Index Scan";
            string rest = usingIdx > 0 ? trimmed[7..usingIdx].Trim() : trimmed[7..].Trim();
            relation = ExtractFirstWord(rest);
            if (usingIdx > 0)
            {
                string afterUsing = trimmed[(usingIdx + 7)..].Trim();
                ExtractIndexAndCond(afterUsing, out indexName, out filter);
            }
        }

        return (nodeType, relation, indexName, filter);
    }

    private static void ExtractIndexAndCond(string afterUsing, out string? indexName, out string? cond)
    {
        indexName = null;
        cond = null;

        int parenStart = afterUsing.IndexOf('(', StringComparison.Ordinal);
        string head = parenStart >= 0 ? afterUsing[..parenStart].Trim() : afterUsing.Trim();
        if (parenStart >= 0 && afterUsing.EndsWith(')'))
        {
            cond = afterUsing[(parenStart + 1)..^1].Trim();
        }

        if (head.StartsWith("COVERING INDEX ", StringComparison.OrdinalIgnoreCase))
        {
            indexName = head["COVERING INDEX ".Length..].Trim();
        }
        else if (head.StartsWith("INDEX ", StringComparison.OrdinalIgnoreCase))
        {
            indexName = head["INDEX ".Length..].Trim();
        }
        else if (!string.IsNullOrWhiteSpace(head))
        {
            indexName = head;
        }
    }

    private static string? ExtractFirstWord(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        int space = text.IndexOf(' ', StringComparison.Ordinal);
        string first = space > 0 ? text[..space] : text;
        return first.Trim('"');
    }

    private static string SerializeRawJson(IReadOnlyList<RawPlanRow> rows)
    {
        using MemoryStream ms = new();
        using (Utf8JsonWriter writer = new(ms, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartArray();
            foreach (RawPlanRow row in rows)
            {
                writer.WriteStartObject();
                writer.WriteNumber("id", row.Id);
                writer.WriteNumber("parent", row.ParentId);
                writer.WriteString("detail", row.Detail);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
