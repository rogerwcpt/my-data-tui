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
}

/// <summary>
/// Pure C#, lock-free, FK-aware SQL completion engine designed for DataGrip-grade JOIN and column suggestions.
/// </summary>
public static class SqlCompletionEngine
{
    private static readonly string[] SelectKeywords =
    [
        "DISTINCT", "COUNT(*)", "COALESCE()", "CASE WHEN", "CAST()", "NOW()", "CURRENT_TIMESTAMP",
        "SUM()", "AVG()", "MIN()", "MAX()", "STRING_AGG()", "JSONB_AGG()", "ROW_NUMBER() OVER ()",
        "FROM", "AS",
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

        if (!string.IsNullOrEmpty(ctx.DotQualifier))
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
                    AddOnCompletions(ctx, snapshot, candidates);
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
                    AddColumnAndExpressionCompletions(ctx, snapshot, candidates);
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

    private static void AddDotQualifiedCompletions(
        SqlCompletionContext ctx,
        SchemaSnapshot snapshot,
        List<CompletionItem> candidates)
    {
        string qualifier = ctx.DotQualifier!;

        // 1. Check in-scope table/CTE aliases and names first.
        TableReference? matchedRef = ctx.TablesInScope.FirstOrDefault(r =>
            (r.ResolvedTable is not null || r.ResolvedCte is not null) &&
            ((r.Alias is not null && r.Alias.Equals(qualifier, StringComparison.OrdinalIgnoreCase)) ||
             r.TableName.Equals(qualifier, StringComparison.OrdinalIgnoreCase)));

        if (matchedRef is not null)
        {
            // Determine if there's an FK-expected target column on the RHS of ON <lhsQual>.<lhsCol> = <qualifier>.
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

                    string detail = string.IsNullOrEmpty(badge)
                        ? $"{col.DataType}{(col.IsNullable ? " NULL" : " NOT NULL")}"
                        : $"{badge} • {col.DataType}";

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
            else if (matchedRef.ResolvedCte is CteDefinition cte)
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

            return;
        }

        // 2. Check schema qualification (e.g. "public." or "analytics.").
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

        // 1. Explicit FK relationships (outbound & inbound from every resolved table in scope).
        foreach (TableReference sourceRef in ctx.TablesInScope)
        {
            if (sourceRef.ResolvedTable is not TableInfo sourceTable)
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
            if (sourceRef.ResolvedTable is not TableInfo sourceTable)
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
        List<CompletionItem> candidates)
    {
        TableReference? rightRef = ctx.PendingJoinTable ?? (ctx.TablesInScope.Count > 0 ? ctx.TablesInScope[^1] : null);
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

        // Also offer in-scope aliases and qualified columns.
        AddColumnAndExpressionCompletions(ctx, snapshot, candidates);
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

            int publicBonus = table.Schema.Equals("public", StringComparison.OrdinalIgnoreCase) ? 20 : 0;

            candidates.Add(new CompletionItem(
                Label: refText,
                InsertText: refText,
                Kind: kind,
                Detail: $"{table.FullName} ({table.Kind})",
                Score: 600 + publicBonus + fuzzy.Value,
                ReplaceStart: ctx.ReplaceStart,
                ReplaceLength: ctx.ReplaceLength));
        }

        AddSchemaCandidates(ctx, snapshot, candidates, baseScore: 500);
    }

    private static void AddColumnAndExpressionCompletions(
        SqlCompletionContext ctx,
        SchemaSnapshot snapshot,
        List<CompletionItem> candidates)
    {
        bool multipleTables = ctx.TablesInScope.Count > 1;

        foreach (TableReference tblRef in ctx.TablesInScope)
        {
            // Suggest alias/table qualifier itself (e.g., "u" -> "u.")
            string qual = tblRef.EffectiveQualifier;
            int? qualFuzzy = FuzzyMatcher.Score(qual, ctx.Prefix);
            if (qualFuzzy is not null)
            {
                candidates.Add(new CompletionItem(
                    Label: qual,
                    InsertText: qual,
                    Kind: CompletionItemKind.Alias,
                    Detail: tblRef.Alias is not null ? $"alias → {tblRef.TableName}" : tblRef.TableName,
                    Score: 520 + qualFuzzy.Value,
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
                    candidates.Add(new CompletionItem(
                        Label: insert,
                        InsertText: insert,
                        Kind: CompletionItemKind.Column,
                        Detail: $"{pkTag}{col.DataType} ({table.Name})",
                        Score: 550 + fuzzy.Value + (col.IsPrimaryKey ? 20 : 0),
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
                        Score: 550 + fuzzy.Value,
                        ReplaceStart: ctx.ReplaceStart,
                        ReplaceLength: ctx.ReplaceLength));
                }
            }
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
        // Direction A: sourceTable has <target_singular>_id and targetTable has id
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

        // Direction B: targetTable has <source_singular>_id and sourceTable has id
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
        => table.Schema.Equals("public", StringComparison.OrdinalIgnoreCase)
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
public partial class CompletionJsonContext : JsonSerializerContext;
