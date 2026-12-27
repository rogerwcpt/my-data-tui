using System.Text.Json.Serialization;
using MyDb.Schema;

namespace MyDb.Completion;

[JsonConverter(typeof(JsonStringEnumConverter<CompletionItemKind>))]
public enum CompletionItemKind
{
    JoinSnippet,
    OnCondition,
    Column,
    Table,
    View,
    Cte,
    Alias,
    Schema,
    Keyword,
    Function,
    JsonKey,
}

public sealed record CompletionItem(
    string Label,
    string InsertText,
    CompletionItemKind Kind,
    string Detail,
    int Score,
    int ReplaceStart,
    int ReplaceLength);

public sealed record CompletionOptions
{
    public int MaxItems { get; init; } = 30;
    public IReadOnlyDictionary<(string TableA, string TableB), int>? RecentJoinPairs { get; init; }
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? ObservedJsonPaths { get; init; }
    public string? Dialect { get; init; }
}

/// <summary>
/// Pure C#, lock-free, FK-aware SQL completion engine supporting DataGrip-grade JOIN/ON snippets,
/// derived tables, correlated subqueries, JSON/JSONB path completion, and built-in/schema function signatures.
/// </summary>
public static class SqlCompletionEngine
{
    private static readonly string[] SelectKeywords =
    [
        "DISTINCT", "CASE WHEN", "CAST()", "CURRENT_TIMESTAMP", "FROM", "AS",
    ];

    private static readonly string[] WhereKeywords =
    [
        "AND", "OR", "NOT", "IN", "IS NULL", "IS NOT NULL", "BETWEEN", "LIKE", "ILIKE", "EXISTS",
        "GROUP BY", "ORDER BY", "LIMIT",
    ];

    private static readonly string[] TopLevelKeywords =
    [
        "SELECT", "WITH", "INSERT INTO", "UPDATE", "DELETE FROM", "EXPLAIN", "EXPLAIN ANALYZE",
        "SHOW", "BEGIN", "COMMIT", "ROLLBACK",
    ];

    public static IReadOnlyList<CompletionItem> Complete(
        string sql,
        int cursorOffset,
        SchemaSnapshot snapshot,
        CompletionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        options ??= new CompletionOptions();

        SqlCompletionContext ctx = SqlScopeAnalyzer.Analyze(sql, cursorOffset, snapshot);
        if (ctx.InsideLiteralOrComment)
        {
            return [];
        }

        List<CompletionItem> candidates = [];

        if (ctx.JsonContext is not null)
        {
            AddJsonPathCompletions(ctx, snapshot, options, candidates);
        }
        else if (!string.IsNullOrEmpty(ctx.DotQualifier))
        {
            AddDotQualifiedCompletions(ctx, snapshot, candidates);
        }
        else
        {
            switch (ctx.Clause)
            {
                case SqlClause.Join:
                    AddJoinCompletions(ctx, snapshot, options, candidates);
                    break;
                case SqlClause.On:
                    AddOnCompletions(ctx, snapshot, options, candidates);
                    break;
                case SqlClause.From:
                case SqlClause.InsertInto:
                case SqlClause.Update:
                case SqlClause.DeleteFrom:
                    AddRelationCompletions(ctx, snapshot, candidates);
                    break;
                case SqlClause.Select:
                case SqlClause.Where:
                case SqlClause.GroupBy:
                case SqlClause.Having:
                case SqlClause.OrderBy:
                case SqlClause.Set:
                case SqlClause.Returning:
                    AddColumnAndExpressionCompletions(ctx, snapshot, options, candidates);
                    break;
                default:
                    AddFallbackCompletions(ctx, snapshot, candidates);
                    break;
            }
        }

        // Deduplicate by InsertText (keeping highest score), then sort descending by score, then label.
        Dictionary<string, CompletionItem> bestByInsert = new(StringComparer.OrdinalIgnoreCase);
        foreach (CompletionItem item in candidates)
        {
            if (!bestByInsert.TryGetValue(item.InsertText, out CompletionItem? existing) ||
                item.Score > existing.Score)
            {
                bestByInsert[item.InsertText] = item;
            }
        }

        return bestByInsert.Values
            .OrderByDescending(static x => x.Score)
            .ThenBy(static x => x.Label, StringComparer.OrdinalIgnoreCase)
            .Take(options.MaxItems > 0 ? options.MaxItems : 30)
            .ToList();
    }

    /// <summary>
    /// Returns live function signature help (parameters, active parameter index, and return type)
    /// when the cursor is inside a built-in or user-defined SQL function call.
    /// </summary>
    public static FunctionSignatureHelp? GetSignatureHelp(
        string sql,
        int cursorOffset,
        SchemaSnapshot snapshot,
        CompletionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        (string FunctionName, int ActiveParameterIndex)? call = SqlScopeAnalyzer.FindEnclosingFunctionCall(sql, cursorOffset);
        if (call is null)
        {
            return null;
        }

        IReadOnlyList<SqlFunctionSignature> sigs = BuiltInFunctionCatalog.FindSignatures(
            call.Value.FunctionName,
            snapshot,
            options?.Dialect);

        if (sigs.Count == 0)
        {
            return null;
        }

        return new FunctionSignatureHelp(call.Value.FunctionName, call.Value.ActiveParameterIndex, sigs);
    }

    private static void AddJsonPathCompletions(
        SqlCompletionContext ctx,
        SchemaSnapshot snapshot,
        CompletionOptions options,
        List<CompletionItem> candidates)
    {
        JsonPathCompletionContext jsonCtx = ctx.JsonContext!;
        HashSet<string> allPaths = new(StringComparer.Ordinal);

        // Locate the referenced column on a table in scope (or fallback to any matching column in scope).
        TableReference? targetRef = null;
        if (!string.IsNullOrEmpty(jsonCtx.TableQualifier))
        {
            targetRef = ctx.TablesInScope.FirstOrDefault(r =>
                (r.Alias is not null && r.Alias.Equals(jsonCtx.TableQualifier, StringComparison.OrdinalIgnoreCase)) ||
                r.TableName.Equals(jsonCtx.TableQualifier, StringComparison.OrdinalIgnoreCase));
        }

        IEnumerable<TableReference> searchRefs = targetRef is not null ? [targetRef] : ctx.TablesInScope;
        foreach (TableReference r in searchRefs)
        {
            TableInfo? tbl = r.ResolvedTable;
            string colName = jsonCtx.ColumnName;

            if (tbl is null && r.DerivedColumns is not null)
            {
                InferredColumn? derived = r.DerivedColumns.FirstOrDefault(c =>
                    c.Name.Equals(jsonCtx.ColumnName, StringComparison.OrdinalIgnoreCase));
                if (derived?.SourceTable is not null && !string.IsNullOrEmpty(derived.SourceColumn))
                {
                    tbl = derived.SourceTable;
                    colName = derived.SourceColumn;
                }
            }

            if (tbl is not null)
            {
                ColumnInfo? col = tbl.FindColumn(colName);
                if (col?.JsonPaths is not null)
                {
                    foreach (string p in col.JsonPaths)
                    {
                        allPaths.Add(p);
                    }
                }

                CollectObservedPaths(options.ObservedJsonPaths, $"{tbl.FullName}.{colName}", allPaths);
                CollectObservedPaths(options.ObservedJsonPaths, $"{tbl.Name}.{colName}", allPaths);
            }
        }

        // Also check column-only fallback in ObservedJsonPaths.
        CollectObservedPaths(options.ObservedJsonPaths, jsonCtx.ColumnName, allPaths);

        // If user hasn't typed FROM yet, fall back to matching columns with JsonPaths across the snapshot.
        if (allPaths.Count == 0 && ctx.TablesInScope.Count == 0)
        {
            foreach (TableInfo tbl in snapshot.Tables)
            {
                ColumnInfo? col = tbl.FindColumn(jsonCtx.ColumnName);
                if (col?.JsonPaths is not null)
                {
                    foreach (string p in col.JsonPaths)
                    {
                        allPaths.Add(p);
                    }
                }
            }
        }

        if (allPaths.Count == 0)
        {
            return;
        }

        // Match children at the current ParentPath depth.
        string parentPrefix = jsonCtx.ParentPath.Count > 0
            ? string.Join('.', jsonCtx.ParentPath) + "."
            : string.Empty;

        Dictionary<string, bool> childKeysHasNested = new(StringComparer.Ordinal);
        foreach (string path in allPaths)
        {
            if (parentPrefix.Length > 0)
            {
                if (!path.StartsWith(parentPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                string remainder = path[parentPrefix.Length..];
                if (string.IsNullOrEmpty(remainder))
                {
                    continue;
                }

                int dot = remainder.IndexOf('.', StringComparison.Ordinal);
                string key = dot > 0 ? remainder[..dot] : remainder;
                bool hasChildren = dot > 0;
                childKeysHasNested[key] = childKeysHasNested.TryGetValue(key, out bool prev) ? (prev || hasChildren) : hasChildren;
            }
            else
            {
                int dot = path.IndexOf('.', StringComparison.Ordinal);
                string key = dot > 0 ? path[..dot] : path;
                bool hasChildren = dot > 0;
                childKeysHasNested[key] = childKeysHasNested.TryGetValue(key, out bool prev) ? (prev || hasChildren) : hasChildren;
            }
        }

        foreach ((string key, bool hasNested) in childKeysHasNested)
        {
            int? fuzzy = FuzzyMatcher.Score(key, ctx.Prefix);
            if (fuzzy is null)
            {
                continue;
            }

            string insertText = jsonCtx.InsideQuotes
                ? key
                : (jsonCtx.IsPathArraySyntax ? $"'{{{key}}}'" : $"'{key}'");

            string detail = hasNested
                ? $"json object ({jsonCtx.ColumnName})"
                : $"json key ({jsonCtx.ColumnName})";

            candidates.Add(new CompletionItem(
                Label: key,
                InsertText: insertText,
                Kind: CompletionItemKind.JsonKey,
                Detail: detail,
                Score: 650 + fuzzy.Value + (hasNested ? 15 : 0),
                ReplaceStart: ctx.ReplaceStart,
                ReplaceLength: ctx.ReplaceLength));
        }
    }

    private static void CollectObservedPaths(
        IReadOnlyDictionary<string, IReadOnlyList<string>>? observed,
        string key,
        HashSet<string> target)
    {
        if (observed is null)
        {
            return;
        }

        if (observed.TryGetValue(key, out IReadOnlyList<string>? paths))
        {
            foreach (string p in paths)
            {
                target.Add(p);
            }
        }
    }

    private static void AddDotQualifiedCompletions(
        SqlCompletionContext ctx,
        SchemaSnapshot snapshot,
        List<CompletionItem> candidates)
    {
        string qualifier = ctx.DotQualifier!;

        // 1. Check in-scope table/CTE/derived-table aliases and names first (inner scope preferred).
        TableReference? matchedRef = ctx.TablesInScope.FirstOrDefault(r =>
            r.HasResolvedColumns &&
            ((r.Alias is not null && r.Alias.Equals(qualifier, StringComparison.OrdinalIgnoreCase)) ||
             r.TableName.Equals(qualifier, StringComparison.OrdinalIgnoreCase)));

        if (matchedRef is not null)
        {
            HashSet<string>? fkBoostColumns = ResolveExpectedOnRhsColumns(ctx, snapshot, matchedRef);

            if (matchedRef.ResolvedTable is TableInfo table)
            {
                foreach (ColumnInfo col in table.Columns)
                {
                    int? fuzzy = FuzzyMatcher.Score(col.Name, ctx.Prefix);
                    if (fuzzy is null)
                    {
                        continue;
                    }

                    bool isFk = snapshot.IsForeignKeyColumn(table, col.Name);
                    string badge = (col.IsPrimaryKey, isFk) switch
                    {
                        (true, true) => "PK, FK",
                        (true, false) => "PK",
                        (false, true) => "FK",
                        _ => string.Empty,
                    };

                    string scopeSuffix = matchedRef.IsOuterScope ? " • outer" : string.Empty;
                    string detail = string.IsNullOrEmpty(badge)
                        ? $"{col.DataType}{(col.IsNullable ? " NULL" : " NOT NULL")}{scopeSuffix}"
                        : $"{badge} • {col.DataType}{scopeSuffix}";

                    int bonus = (col.IsPrimaryKey ? 30 : 0) + (isFk ? 15 : 0);
                    if (fkBoostColumns is not null && fkBoostColumns.Contains(col.Name))
                    {
                        bonus += 250;
                    }

                    candidates.Add(new CompletionItem(
                        Label: col.Name,
                        InsertText: col.Name,
                        Kind: CompletionItemKind.Column,
                        Detail: detail,
                        Score: fuzzy.Value + 400 + bonus,
                        ReplaceStart: ctx.ReplaceStart,
                        ReplaceLength: ctx.ReplaceLength));
                }
            }
            else if (matchedRef.DerivedColumns is not null)
            {
                foreach (InferredColumn col in matchedRef.DerivedColumns)
                {
                    int? fuzzy = FuzzyMatcher.Score(col.Name, ctx.Prefix);
                    if (fuzzy is null)
                    {
                        continue;
                    }

                    string detail = string.IsNullOrEmpty(col.DataType)
                        ? $"subquery {matchedRef.EffectiveQualifier}"
                        : $"{col.DataType} • subquery {matchedRef.EffectiveQualifier}";

                    candidates.Add(new CompletionItem(
                        Label: col.Name,
                        InsertText: col.Name,
                        Kind: CompletionItemKind.Column,
                        Detail: detail,
                        Score: fuzzy.Value + 400,
                        ReplaceStart: ctx.ReplaceStart,
                        ReplaceLength: ctx.ReplaceLength));
                }
            }
            else if (matchedRef.ResolvedCte is CteDefinition cte)
            {
                if (cte.InferredColumns is not null)
                {
                    foreach (InferredColumn col in cte.InferredColumns)
                    {
                        int? fuzzy = FuzzyMatcher.Score(col.Name, ctx.Prefix);
                        if (fuzzy is null)
                        {
                            continue;
                        }

                        string detail = string.IsNullOrEmpty(col.DataType)
                            ? $"CTE {cte.Name}"
                            : $"{col.DataType} • CTE {cte.Name}";

                        candidates.Add(new CompletionItem(
                            Label: col.Name,
                            InsertText: col.Name,
                            Kind: CompletionItemKind.Column,
                            Detail: detail,
                            Score: fuzzy.Value + 400,
                            ReplaceStart: ctx.ReplaceStart,
                            ReplaceLength: ctx.ReplaceLength));
                    }
                }
                else
                {
                    foreach (string colName in cte.Columns)
                    {
                        int? fuzzy = FuzzyMatcher.Score(colName, ctx.Prefix);
                        if (fuzzy is null)
                        {
                            continue;
                        }

                        candidates.Add(new CompletionItem(
                            Label: colName,
                            InsertText: colName,
                            Kind: CompletionItemKind.Column,
                            Detail: $"CTE {cte.Name}",
                            Score: fuzzy.Value + 400,
                            ReplaceStart: ctx.ReplaceStart,
                            ReplaceLength: ctx.ReplaceLength));
                    }
                }
            }

            return;
        }

        // 2. Check schema qualification (e.g. "public." or "analytics." or "main.").
        if (snapshot.HasSchema(qualifier))
        {
            foreach (TableInfo table in snapshot.GetTablesInSchema(qualifier))
            {
                int? fuzzy = FuzzyMatcher.Score(table.Name, ctx.Prefix);
                if (fuzzy is null)
                {
                    continue;
                }

                CompletionItemKind kind = table.Kind is RelationKind.View or RelationKind.MaterializedView
                    ? CompletionItemKind.View
                    : CompletionItemKind.Table;

                candidates.Add(new CompletionItem(
                    Label: table.Name,
                    InsertText: table.Name,
                    Kind: kind,
                    Detail: $"{table.Schema}.{table.Name} ({table.Kind})",
                    Score: fuzzy.Value + 350,
                    ReplaceStart: ctx.ReplaceStart,
                    ReplaceLength: ctx.ReplaceLength));
            }

            foreach (FunctionInfo fn in snapshot.GetFunctionsInSchema(qualifier))
            {
                int? fuzzy = FuzzyMatcher.Score(fn.Name, ctx.Prefix);
                if (fuzzy is null)
                {
                    continue;
                }

                candidates.Add(new CompletionItem(
                    Label: $"{fn.Name}({fn.Arguments})",
                    InsertText: $"{fn.Name}()",
                    Kind: CompletionItemKind.Function,
                    Detail: $"-> {fn.ReturnType} ({fn.Language})",
                    Score: fuzzy.Value + 310,
                    ReplaceStart: ctx.ReplaceStart,
                    ReplaceLength: ctx.ReplaceLength));
            }
        }
    }

    private static void AddJoinCompletions(
        SqlCompletionContext ctx,
        SchemaSnapshot snapshot,
        CompletionOptions options,
        List<CompletionItem> candidates)
    {
        HashSet<string> usedAliases = CollectUsedAliases(ctx.TablesInScope);
        HashSet<string> explicitFkPairs = new(StringComparer.OrdinalIgnoreCase);

        // 1. Explicit FK relationships (outbound & inbound from every resolved table in current scope).
        foreach (TableReference sourceRef in ctx.TablesInScope)
        {
            if (sourceRef.IsOuterScope || sourceRef.ResolvedTable is not TableInfo sourceTable)
            {
                continue;
            }

            // Outbound FKs: sourceTable.fk_col -> targetTable.pk_col
            foreach (ForeignKeyInfo fk in snapshot.GetOutboundForeignKeys(sourceTable))
            {
                TableInfo? targetTable = snapshot.FindTable(fk.ToSchema, fk.ToTable);
                if (targetTable is null)
                {
                    continue;
                }

                int? fuzzy = ScoreRelationMatch(targetTable, ctx.Prefix);
                if (fuzzy is null)
                {
                    continue;
                }

                string targetAlias = AliasGenerator.Generate(targetTable.Name, usedAliases);
                string tableRefText = FormatTableReference(targetTable);
                string onExpr = BuildJoinCondition(
                    targetAlias, fk.ToColumns,
                    sourceRef.EffectiveQualifier, fk.FromColumns);
                string snippet = $"{tableRefText} {targetAlias} ON {onExpr}";

                int historyBoost = GetHistoryBoost(sourceTable.Name, targetTable.Name, options.RecentJoinPairs);
                explicitFkPairs.Add(MakePairKey(sourceRef.EffectiveQualifier, targetTable.FullName));

                candidates.Add(new CompletionItem(
                    Label: snippet,
                    InsertText: snippet,
                    Kind: CompletionItemKind.JoinSnippet,
                    Detail: $"FK {fk.Name} ({sourceRef.EffectiveQualifier} → {targetTable.Name})",
                    Score: 1000 + fuzzy.Value + historyBoost,
                    ReplaceStart: ctx.ReplaceStart,
                    ReplaceLength: ctx.ReplaceLength));
            }

            // Inbound FKs: targetTable.fk_col -> sourceTable.pk_col
            foreach (ForeignKeyInfo fk in snapshot.GetInboundForeignKeys(sourceTable))
            {
                TableInfo? targetTable = snapshot.FindTable(fk.FromSchema, fk.FromTable);
                if (targetTable is null)
                {
                    continue;
                }

                int? fuzzy = ScoreRelationMatch(targetTable, ctx.Prefix);
                if (fuzzy is null)
                {
                    continue;
                }

                string targetAlias = AliasGenerator.Generate(targetTable.Name, usedAliases);
                string tableRefText = FormatTableReference(targetTable);
                string onExpr = BuildJoinCondition(
                    targetAlias, fk.FromColumns,
                    sourceRef.EffectiveQualifier, fk.ToColumns);
                string snippet = $"{tableRefText} {targetAlias} ON {onExpr}";

                int historyBoost = GetHistoryBoost(sourceTable.Name, targetTable.Name, options.RecentJoinPairs);
                explicitFkPairs.Add(MakePairKey(sourceRef.EffectiveQualifier, targetTable.FullName));

                candidates.Add(new CompletionItem(
                    Label: snippet,
                    InsertText: snippet,
                    Kind: CompletionItemKind.JoinSnippet,
                    Detail: $"FK {fk.Name} ({targetTable.Name} → {sourceRef.EffectiveQualifier})",
                    Score: 990 + fuzzy.Value + historyBoost,
                    ReplaceStart: ctx.ReplaceStart,
                    ReplaceLength: ctx.ReplaceLength));
            }
        }

        // 2. Implicit naming-convention joins (when databases omit explicit FK constraints).
        foreach (TableReference sourceRef in ctx.TablesInScope)
        {
            if (sourceRef.IsOuterScope || sourceRef.ResolvedTable is not TableInfo sourceTable)
            {
                continue;
            }

            foreach (TableInfo targetTable in snapshot.Tables)
            {
                if (targetTable.FullName.Equals(sourceTable.FullName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (explicitFkPairs.Contains(MakePairKey(sourceRef.EffectiveQualifier, targetTable.FullName)))
                {
                    continue;
                }

                int? fuzzy = ScoreRelationMatch(targetTable, ctx.Prefix);
                if (fuzzy is null)
                {
                    continue;
                }

                (string TargetCol, string SourceCol)? implicitMatch = FindImplicitNamingJoin(sourceTable, targetTable);
                if (implicitMatch is null)
                {
                    continue;
                }

                string targetAlias = AliasGenerator.Generate(targetTable.Name, usedAliases);
                string tableRefText = FormatTableReference(targetTable);
                string snippet = $"{tableRefText} {targetAlias} ON {targetAlias}.{implicitMatch.Value.TargetCol} = {sourceRef.EffectiveQualifier}.{implicitMatch.Value.SourceCol}";

                int historyBoost = GetHistoryBoost(sourceTable.Name, targetTable.Name, options.RecentJoinPairs);

                candidates.Add(new CompletionItem(
                    Label: snippet,
                    InsertText: snippet,
                    Kind: CompletionItemKind.JoinSnippet,
                    Detail: "Implicit JOIN (naming heuristic)",
                    Score: 760 + fuzzy.Value + historyBoost,
                    ReplaceStart: ctx.ReplaceStart,
                    ReplaceLength: ctx.ReplaceLength));
            }
        }

        // 3. All CTEs, tables, views, and schemas (with history boost for recently joined pairs).
        foreach (CteDefinition cte in ctx.Ctes)
        {
            int? fuzzy = FuzzyMatcher.Score(cte.Name, ctx.Prefix);
            if (fuzzy is null)
            {
                continue;
            }

            candidates.Add(new CompletionItem(
                Label: cte.Name,
                InsertText: cte.Name,
                Kind: CompletionItemKind.Cte,
                Detail: "CTE",
                Score: 600 + fuzzy.Value,
                ReplaceStart: ctx.ReplaceStart,
                ReplaceLength: ctx.ReplaceLength));
        }

        foreach (TableInfo table in snapshot.Tables)
        {
            int? fuzzy = ScoreRelationMatch(table, ctx.Prefix);
            if (fuzzy is null)
            {
                continue;
            }

            int historyBoost = 0;
            foreach (TableReference src in ctx.TablesInScope)
            {
                historyBoost = Math.Max(historyBoost, GetHistoryBoost(src.TableName, table.Name, options.RecentJoinPairs));
            }

            string refText = FormatTableReference(table);
            CompletionItemKind kind = table.Kind is RelationKind.View or RelationKind.MaterializedView
                ? CompletionItemKind.View
                : CompletionItemKind.Table;

            candidates.Add(new CompletionItem(
                Label: refText,
                InsertText: refText,
                Kind: kind,
                Detail: historyBoost > 0 ? $"{table.FullName} • recently joined" : $"{table.FullName} ({table.Kind})",
                Score: 450 + fuzzy.Value + historyBoost,
                ReplaceStart: ctx.ReplaceStart,
                ReplaceLength: ctx.ReplaceLength));
        }

        AddSchemaCandidates(ctx, snapshot, candidates, baseScore: 300);
    }

    private static void AddOnCompletions(
        SqlCompletionContext ctx,
        SchemaSnapshot snapshot,
        CompletionOptions options,
        List<CompletionItem> candidates)
    {
        TableReference? rightRef = ctx.PendingJoinTable ?? ctx.TablesInScope.LastOrDefault(static r => !r.IsOuterScope);
        if (rightRef?.ResolvedTable is TableInfo rightTable)
        {
            HashSet<string> emittedPairs = new(StringComparer.OrdinalIgnoreCase);

            foreach (TableReference leftRef in ctx.TablesInScope)
            {
                if (ReferenceEquals(leftRef, rightRef) || leftRef.ResolvedTable is not TableInfo leftTable)
                {
                    continue;
                }

                // Outbound FKs from rightTable -> leftTable
                foreach (ForeignKeyInfo fk in snapshot.GetOutboundForeignKeys(rightTable))
                {
                    if (!fk.ToFullName.Equals(leftTable.FullName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string cond = BuildJoinCondition(rightRef.EffectiveQualifier, fk.FromColumns, leftRef.EffectiveQualifier, fk.ToColumns);
                    int? fuzzy = FuzzyMatcher.Score(cond, ctx.Prefix);
                    if (fuzzy is null)
                    {
                        continue;
                    }

                    emittedPairs.Add($"{rightRef.EffectiveQualifier}|{leftRef.EffectiveQualifier}");
                    candidates.Add(new CompletionItem(
                        Label: cond,
                        InsertText: cond,
                        Kind: CompletionItemKind.OnCondition,
                        Detail: $"FK {fk.Name}",
                        Score: 1050 + fuzzy.Value,
                        ReplaceStart: ctx.ReplaceStart,
                        ReplaceLength: ctx.ReplaceLength));
                }

                // Outbound FKs from leftTable -> rightTable
                foreach (ForeignKeyInfo fk in snapshot.GetOutboundForeignKeys(leftTable))
                {
                    if (!fk.ToFullName.Equals(rightTable.FullName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string cond = BuildJoinCondition(rightRef.EffectiveQualifier, fk.ToColumns, leftRef.EffectiveQualifier, fk.FromColumns);
                    int? fuzzy = FuzzyMatcher.Score(cond, ctx.Prefix);
                    if (fuzzy is null)
                    {
                        continue;
                    }

                    emittedPairs.Add($"{rightRef.EffectiveQualifier}|{leftRef.EffectiveQualifier}");
                    candidates.Add(new CompletionItem(
                        Label: cond,
                        InsertText: cond,
                        Kind: CompletionItemKind.OnCondition,
                        Detail: $"FK {fk.Name}",
                        Score: 1040 + fuzzy.Value,
                        ReplaceStart: ctx.ReplaceStart,
                        ReplaceLength: ctx.ReplaceLength));
                }

                // Implicit naming heuristic fallback
                if (!emittedPairs.Contains($"{rightRef.EffectiveQualifier}|{leftRef.EffectiveQualifier}"))
                {
                    (string RightCol, string LeftCol)? implicitMatch = FindImplicitNamingJoin(leftTable, rightTable);
                    if (implicitMatch is not null)
                    {
                        string cond = $"{rightRef.EffectiveQualifier}.{implicitMatch.Value.RightCol} = {leftRef.EffectiveQualifier}.{implicitMatch.Value.LeftCol}";
                        int? fuzzy = FuzzyMatcher.Score(cond, ctx.Prefix);
                        if (fuzzy is not null)
                        {
                            candidates.Add(new CompletionItem(
                                Label: cond,
                                InsertText: cond,
                                Kind: CompletionItemKind.OnCondition,
                                Detail: "Implicit ON (naming heuristic)",
                                Score: 820 + fuzzy.Value,
                                ReplaceStart: ctx.ReplaceStart,
                                ReplaceLength: ctx.ReplaceLength));
                        }
                    }
                }
            }
        }
        else if (rightRef?.DerivedColumns is not null && rightRef.DerivedColumns.Count > 0)
        {
            // Suggest ON conditions linking derived table columns (via source FK or naming heuristic) to prior tables in scope.
            foreach (TableReference leftRef in ctx.TablesInScope)
            {
                if (ReferenceEquals(leftRef, rightRef) || leftRef.ResolvedTable is not TableInfo leftTable)
                {
                    continue;
                }

                foreach (InferredColumn dCol in rightRef.DerivedColumns)
                {
                    string? matchedLeftCol = null;
                    string detail = "Subquery ON (naming heuristic)";

                    if (dCol.SourceTable is not null && !string.IsNullOrEmpty(dCol.SourceColumn))
                    {
                        foreach (ForeignKeyInfo fk in snapshot.GetOutboundForeignKeys(dCol.SourceTable))
                        {
                            if (fk.ToFullName.Equals(leftTable.FullName, StringComparison.OrdinalIgnoreCase) &&
                                fk.FromColumns.Count == 1 &&
                                fk.FromColumns[0].Equals(dCol.SourceColumn, StringComparison.OrdinalIgnoreCase))
                            {
                                matchedLeftCol = fk.ToColumns[0];
                                detail = $"FK {fk.Name} (via subquery)";
                                break;
                            }
                        }
                    }

                    if (matchedLeftCol is null && leftTable.FindColumn("id") is not null)
                    {
                        foreach (string fkCandidate in BuildFkColumnCandidates(leftTable.Name))
                        {
                            if (dCol.Name.Equals(fkCandidate, StringComparison.OrdinalIgnoreCase))
                            {
                                matchedLeftCol = "id";
                                break;
                            }
                        }
                    }

                    if (matchedLeftCol is not null)
                    {
                        string cond = $"{rightRef.EffectiveQualifier}.{dCol.Name} = {leftRef.EffectiveQualifier}.{matchedLeftCol}";
                        int? fuzzy = FuzzyMatcher.Score(cond, ctx.Prefix);
                        if (fuzzy is not null)
                        {
                            candidates.Add(new CompletionItem(
                                Label: cond,
                                InsertText: cond,
                                Kind: CompletionItemKind.OnCondition,
                                Detail: detail,
                                Score: 920 + fuzzy.Value,
                                ReplaceStart: ctx.ReplaceStart,
                                ReplaceLength: ctx.ReplaceLength));
                        }
                    }
                }
            }
        }

        // Also offer in-scope aliases and qualified columns.
        AddColumnAndExpressionCompletions(ctx, snapshot, options, candidates);
    }

    private static void AddRelationCompletions(
        SqlCompletionContext ctx,
        SchemaSnapshot snapshot,
        List<CompletionItem> candidates)
    {
        foreach (CteDefinition cte in ctx.Ctes)
        {
            int? fuzzy = FuzzyMatcher.Score(cte.Name, ctx.Prefix);
            if (fuzzy is null)
            {
                continue;
            }

            candidates.Add(new CompletionItem(
                Label: cte.Name,
                InsertText: cte.Name,
                Kind: CompletionItemKind.Cte,
                Detail: "CTE",
                Score: 700 + fuzzy.Value,
                ReplaceStart: ctx.ReplaceStart,
                ReplaceLength: ctx.ReplaceLength));
        }

        foreach (TableInfo table in snapshot.Tables)
        {
            int? fuzzy = ScoreRelationMatch(table, ctx.Prefix);
            if (fuzzy is null)
            {
                continue;
            }

            string refText = FormatTableReference(table);
            CompletionItemKind kind = table.Kind is RelationKind.View or RelationKind.MaterializedView
                ? CompletionItemKind.View
                : CompletionItemKind.Table;

            int defaultSchemaBonus = SchemaSnapshot.IsDefaultSchema(table.Schema) ? 20 : 0;

            candidates.Add(new CompletionItem(
                Label: refText,
                InsertText: refText,
                Kind: kind,
                Detail: $"{table.FullName} ({table.Kind})",
                Score: 600 + defaultSchemaBonus + fuzzy.Value,
                ReplaceStart: ctx.ReplaceStart,
                ReplaceLength: ctx.ReplaceLength));
        }

        AddSchemaCandidates(ctx, snapshot, candidates, baseScore: 500);
    }

    private static void AddColumnAndExpressionCompletions(
        SqlCompletionContext ctx,
        SchemaSnapshot snapshot,
        CompletionOptions options,
        List<CompletionItem> candidates)
    {
        bool multipleTables = ctx.TablesInScope.Count > 1;

        foreach (TableReference tblRef in ctx.TablesInScope)
        {
            string qual = tblRef.EffectiveQualifier;
            int outerPenalty = tblRef.IsOuterScope ? -25 : 0;

            int? qualFuzzy = FuzzyMatcher.Score(qual, ctx.Prefix);
            if (qualFuzzy is not null)
            {
                string detail = tblRef.Alias is not null
                    ? (tblRef.DerivedColumns is not null ? $"subquery {qual}" : $"alias → {tblRef.TableName}")
                    : tblRef.TableName;
                if (tblRef.IsOuterScope)
                {
                    detail += " (outer)";
                }

                candidates.Add(new CompletionItem(
                    Label: qual,
                    InsertText: qual,
                    Kind: CompletionItemKind.Alias,
                    Detail: detail,
                    Score: 520 + outerPenalty + qualFuzzy.Value,
                    ReplaceStart: ctx.ReplaceStart,
                    ReplaceLength: ctx.ReplaceLength));
            }

            if (tblRef.ResolvedTable is TableInfo table)
            {
                foreach (ColumnInfo col in table.Columns)
                {
                    string insert = multipleTables ? $"{qual}.{col.Name}" : col.Name;
                    int? fuzzy = FuzzyMatcher.Score(col.Name, ctx.Prefix)
                        ?? (multipleTables ? FuzzyMatcher.Score(insert, ctx.Prefix) : null);
                    if (fuzzy is null)
                    {
                        continue;
                    }

                    string pkTag = col.IsPrimaryKey ? "PK • " : string.Empty;
                    string outerTag = tblRef.IsOuterScope ? " • outer" : string.Empty;
                    candidates.Add(new CompletionItem(
                        Label: insert,
                        InsertText: insert,
                        Kind: CompletionItemKind.Column,
                        Detail: $"{pkTag}{col.DataType} ({table.Name}){outerTag}",
                        Score: 550 + outerPenalty + fuzzy.Value + (col.IsPrimaryKey ? 20 : 0),
                        ReplaceStart: ctx.ReplaceStart,
                        ReplaceLength: ctx.ReplaceLength));
                }
            }
            else if (tblRef.DerivedColumns is not null)
            {
                foreach (InferredColumn col in tblRef.DerivedColumns)
                {
                    string insert = multipleTables ? $"{qual}.{col.Name}" : col.Name;
                    int? fuzzy = FuzzyMatcher.Score(col.Name, ctx.Prefix)
                        ?? (multipleTables ? FuzzyMatcher.Score(insert, ctx.Prefix) : null);
                    if (fuzzy is null)
                    {
                        continue;
                    }

                    string dt = string.IsNullOrEmpty(col.DataType) ? string.Empty : $"{col.DataType} • ";
                    candidates.Add(new CompletionItem(
                        Label: insert,
                        InsertText: insert,
                        Kind: CompletionItemKind.Column,
                        Detail: $"{dt}subquery {qual}",
                        Score: 550 + outerPenalty + fuzzy.Value,
                        ReplaceStart: ctx.ReplaceStart,
                        ReplaceLength: ctx.ReplaceLength));
                }
            }
            else if (tblRef.ResolvedCte is CteDefinition cte)
            {
                foreach (string colName in cte.Columns)
                {
                    string insert = multipleTables ? $"{qual}.{colName}" : colName;
                    int? fuzzy = FuzzyMatcher.Score(colName, ctx.Prefix)
                        ?? (multipleTables ? FuzzyMatcher.Score(insert, ctx.Prefix) : null);
                    if (fuzzy is null)
                    {
                        continue;
                    }

                    candidates.Add(new CompletionItem(
                        Label: insert,
                        InsertText: insert,
                        Kind: CompletionItemKind.Column,
                        Detail: $"CTE {cte.Name}",
                        Score: 550 + outerPenalty + fuzzy.Value,
                        ReplaceStart: ctx.ReplaceStart,
                        ReplaceLength: ctx.ReplaceLength));
                }
            }
        }

        // User-defined functions from SchemaSnapshot
        foreach (FunctionInfo fn in snapshot.Functions)
        {
            if (fn.IsProcedure)
            {
                continue;
            }

            int? fuzzy = FuzzyMatcher.Score(fn.Name, ctx.Prefix);
            if (fuzzy is null)
            {
                continue;
            }

            candidates.Add(new CompletionItem(
                Label: $"{fn.Name}({fn.Arguments})",
                InsertText: $"{fn.Name}()",
                Kind: CompletionItemKind.Function,
                Detail: $"-> {fn.ReturnType} ({fn.Schema}.{fn.Name})",
                Score: 260 + fuzzy.Value,
                ReplaceStart: ctx.ReplaceStart,
                ReplaceLength: ctx.ReplaceLength));
        }

        // Built-in functions for the active dialect (with signature & return-type hints)
        foreach (SqlFunctionSignature fn in BuiltInFunctionCatalog.GetForDialect(options.Dialect))
        {
            int? fuzzy = FuzzyMatcher.Score(fn.Name, ctx.Prefix);
            if (fuzzy is null)
            {
                continue;
            }

            candidates.Add(new CompletionItem(
                Label: $"{fn.Name}({fn.Arguments})",
                InsertText: $"{fn.Name}()",
                Kind: CompletionItemKind.Function,
                Detail: $"-> {fn.ReturnType} • {fn.Description}",
                Score: 230 + fuzzy.Value,
                ReplaceStart: ctx.ReplaceStart,
                ReplaceLength: ctx.ReplaceLength));
        }

        string[] keywords = ctx.Clause == SqlClause.Select ? SelectKeywords : WhereKeywords;
        foreach (string kw in keywords)
        {
            int? fuzzy = FuzzyMatcher.Score(kw, ctx.Prefix);
            if (fuzzy is null)
            {
                continue;
            }

            CompletionItemKind kind = kw.Contains('(', StringComparison.Ordinal)
                ? CompletionItemKind.Function
                : CompletionItemKind.Keyword;

            candidates.Add(new CompletionItem(
                Label: kw,
                InsertText: kw,
                Kind: kind,
                Detail: kind == CompletionItemKind.Function ? "function" : "keyword",
                Score: 200 + fuzzy.Value,
                ReplaceStart: ctx.ReplaceStart,
                ReplaceLength: ctx.ReplaceLength));
        }
    }

    private static void AddFallbackCompletions(
        SqlCompletionContext ctx,
        SchemaSnapshot snapshot,
        List<CompletionItem> candidates)
    {
        foreach (string kw in TopLevelKeywords)
        {
            int? fuzzy = FuzzyMatcher.Score(kw, ctx.Prefix);
            if (fuzzy is null)
            {
                continue;
            }

            candidates.Add(new CompletionItem(
                Label: kw,
                InsertText: kw,
                Kind: CompletionItemKind.Keyword,
                Detail: "keyword",
                Score: 300 + fuzzy.Value,
                ReplaceStart: ctx.ReplaceStart,
                ReplaceLength: ctx.ReplaceLength));
        }

        AddRelationCompletions(ctx, snapshot, candidates);
    }

    private static void AddSchemaCandidates(
        SqlCompletionContext ctx,
        SchemaSnapshot snapshot,
        List<CompletionItem> candidates,
        int baseScore)
    {
        foreach (string schema in snapshot.Schemas)
        {
            int? fuzzy = FuzzyMatcher.Score(schema, ctx.Prefix);
            if (fuzzy is null)
            {
                continue;
            }

            candidates.Add(new CompletionItem(
                Label: schema,
                InsertText: schema,
                Kind: CompletionItemKind.Schema,
                Detail: "schema",
                Score: baseScore + fuzzy.Value,
                ReplaceStart: ctx.ReplaceStart,
                ReplaceLength: ctx.ReplaceLength));
        }
    }

    private static HashSet<string>? ResolveExpectedOnRhsColumns(
        SqlCompletionContext ctx,
        SchemaSnapshot snapshot,
        TableReference rhsRef)
    {
        if (ctx.Clause != SqlClause.On ||
            string.IsNullOrEmpty(ctx.OnLeftQualifier) ||
            string.IsNullOrEmpty(ctx.OnLeftColumn) ||
            rhsRef.ResolvedTable is not TableInfo rhsTable)
        {
            return null;
        }

        TableReference? lhsRef = ctx.TablesInScope.FirstOrDefault(r =>
            r.EffectiveQualifier.Equals(ctx.OnLeftQualifier, StringComparison.OrdinalIgnoreCase) ||
            r.TableName.Equals(ctx.OnLeftQualifier, StringComparison.OrdinalIgnoreCase));

        if (lhsRef?.ResolvedTable is not TableInfo lhsTable)
        {
            return null;
        }

        HashSet<string> expected = new(StringComparer.OrdinalIgnoreCase);

        foreach (ForeignKeyInfo fk in snapshot.GetOutboundForeignKeys(lhsTable))
        {
            if (fk.ToFullName.Equals(rhsTable.FullName, StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < fk.FromColumns.Count && i < fk.ToColumns.Count; i++)
                {
                    if (fk.FromColumns[i].Equals(ctx.OnLeftColumn, StringComparison.OrdinalIgnoreCase))
                    {
                        expected.Add(fk.ToColumns[i]);
                    }
                }
            }
        }

        foreach (ForeignKeyInfo fk in snapshot.GetOutboundForeignKeys(rhsTable))
        {
            if (fk.ToFullName.Equals(lhsTable.FullName, StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < fk.FromColumns.Count && i < fk.ToColumns.Count; i++)
                {
                    if (fk.ToColumns[i].Equals(ctx.OnLeftColumn, StringComparison.OrdinalIgnoreCase))
                    {
                        expected.Add(fk.FromColumns[i]);
                    }
                }
            }
        }

        return expected.Count > 0 ? expected : null;
    }

    private static (string TargetCol, string SourceCol)? FindImplicitNamingJoin(
        TableInfo sourceTable,
        TableInfo targetTable)
    {
        if (targetTable.FindColumn("id") is not null)
        {
            foreach (string candidateFk in BuildFkColumnCandidates(targetTable.Name))
            {
                ColumnInfo? srcCol = sourceTable.FindColumn(candidateFk);
                if (srcCol is not null)
                {
                    return ("id", srcCol.Name);
                }
            }
        }

        if (sourceTable.FindColumn("id") is not null)
        {
            foreach (string candidateFk in BuildFkColumnCandidates(sourceTable.Name))
            {
                ColumnInfo? tgtCol = targetTable.FindColumn(candidateFk);
                if (tgtCol is not null)
                {
                    return (tgtCol.Name, "id");
                }
            }
        }

        return null;
    }

    private static IEnumerable<string> BuildFkColumnCandidates(string tableName)
    {
        string lower = tableName.ToLowerInvariant();
        yield return lower + "_id";

        if (lower.EndsWith("ies", StringComparison.Ordinal) && lower.Length > 3)
        {
            yield return lower[..^3] + "y_id";
        }
        else if (lower.EndsWith("ses", StringComparison.Ordinal) ||
                 lower.EndsWith("xes", StringComparison.Ordinal) ||
                 lower.EndsWith("ches", StringComparison.Ordinal) ||
                 lower.EndsWith("shes", StringComparison.Ordinal))
        {
            yield return lower[..^2] + "_id";
        }
        else if (lower.EndsWith('s') && lower.Length > 1)
        {
            yield return lower[..^1] + "_id";
        }
    }

    private static string BuildJoinCondition(
        string leftQualifier,
        IReadOnlyList<string> leftCols,
        string rightQualifier,
        IReadOnlyList<string> rightCols)
    {
        int count = Math.Min(leftCols.Count, rightCols.Count);
        if (count == 0)
        {
            return string.Empty;
        }

        if (count == 1)
        {
            return $"{leftQualifier}.{leftCols[0]} = {rightQualifier}.{rightCols[0]}";
        }

        string[] parts = new string[count];
        for (int i = 0; i < count; i++)
        {
            parts[i] = $"{leftQualifier}.{leftCols[i]} = {rightQualifier}.{rightCols[i]}";
        }

        return string.Join(" AND ", parts);
    }

    private static string FormatTableReference(TableInfo table)
        => SchemaSnapshot.IsDefaultSchema(table.Schema)
            ? table.Name
            : table.FullName;

    private static int? ScoreRelationMatch(TableInfo table, string prefix)
        => FuzzyMatcher.Score(table.Name, prefix) ?? FuzzyMatcher.Score(table.FullName, prefix);

    private static HashSet<string> CollectUsedAliases(IReadOnlyList<TableReference> tablesInScope)
    {
        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        foreach (TableReference r in tablesInScope)
        {
            used.Add(r.EffectiveQualifier);
            if (!string.IsNullOrEmpty(r.Alias))
            {
                used.Add(r.Alias);
            }
        }

        return used;
    }

    private static int GetHistoryBoost(
        string tableA,
        string tableB,
        IReadOnlyDictionary<(string TableA, string TableB), int>? recentJoinPairs)
    {
        if (recentJoinPairs is null || recentJoinPairs.Count == 0)
        {
            return 0;
        }

        string a = tableA.ToLowerInvariant();
        string b = tableB.ToLowerInvariant();
        (string, string) key = string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);
        return recentJoinPairs.TryGetValue(key, out int count) ? Math.Min(count * 30, 120) : 0;
    }

    private static string MakePairKey(string sourceQualifier, string targetFullName)
        => $"{sourceQualifier}|{targetFullName}";
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true)]
[JsonSerializable(typeof(CompletionItem))]
[JsonSerializable(typeof(IReadOnlyList<CompletionItem>))]
[JsonSerializable(typeof(SqlFunctionSignature))]
[JsonSerializable(typeof(FunctionSignatureHelp))]
public partial class CompletionJsonContext : JsonSerializerContext;
