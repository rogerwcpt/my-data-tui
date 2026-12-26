using MyDb.Schema;

namespace MyDb.Completion;

public enum SqlClause
{
    Unknown,
    Select,
    From,
    Join,
    On,
    Where,
    GroupBy,
    Having,
    OrderBy,
    InsertInto,
    Update,
    Set,
    DeleteFrom,
    Returning,
}

public sealed record CteDefinition(
    string Name,
    IReadOnlyList<string> Columns);

public sealed record TableReference(
    string? Schema,
    string TableName,
    string? Alias,
    int TokenIndex,
    bool IsJoinTarget,
    TableInfo? ResolvedTable,
    CteDefinition? ResolvedCte)
{
    public string EffectiveQualifier => !string.IsNullOrWhiteSpace(Alias) ? Alias : TableName;
}

public sealed record SqlCompletionContext(
    SqlClause Clause,
    string Prefix,
    int ReplaceStart,
    int ReplaceLength,
    string? DotQualifier,
    bool InsideLiteralOrComment,
    IReadOnlyList<CteDefinition> Ctes,
    IReadOnlyList<TableReference> TablesInScope,
    TableReference? PendingJoinTable,
    string? OnLeftQualifier,
    string? OnLeftColumn);

/// <summary>
/// Error-tolerant SQL clause detector and scope collector for CTEs, tables, aliases, and JOIN/ON state.
/// </summary>
public static class SqlScopeAnalyzer
{
    private static readonly HashSet<string> NonAliasKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "ON", "USING", "WHERE", "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "OUTER", "CROSS",
        "NATURAL", "LATERAL", "GROUP", "ORDER", "HAVING", "LIMIT", "OFFSET", "FETCH",
        "UNION", "INTERSECT", "EXCEPT", "SET", "VALUES", "RETURNING", "INTO", "FOR",
        "WINDOW", "SELECT", "FROM", "WITH", "AND", "OR", "AS",
    };

    public static SqlCompletionContext Analyze(string sql, int cursorOffset, SchemaSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        sql ??= string.Empty;
        int clampedCursor = Math.Clamp(cursorOffset, 0, sql.Length);

        // Locate the active statement span containing the cursor.
        SqlStatementSpan? stmt = SqlStatementSplitter.GetStatementAtCursor(sql, clampedCursor);
        string stmtSql;
        int stmtBaseOffset;
        int relCursor;

        if (stmt is not null && clampedCursor >= stmt.Start && clampedCursor <= stmt.End)
        {
            stmtSql = stmt.Text;
            stmtBaseOffset = stmt.Start;
            relCursor = clampedCursor - stmt.Start;
        }
        else if (stmt is not null && clampedCursor > stmt.End && !sql[stmt.End..clampedCursor].Contains(';', StringComparison.Ordinal))
        {
            stmtSql = sql[stmt.Start..clampedCursor];
            stmtBaseOffset = stmt.Start;
            relCursor = stmtSql.Length;
        }
        else
        {
            stmtSql = string.Empty;
            stmtBaseOffset = clampedCursor;
            relCursor = 0;
        }

        IReadOnlyList<SqlToken> allTokensWithTrivia = SqlLexer.Tokenize(stmtSql, includeTrivia: true);

        // Check if cursor sits strictly inside a string literal, dollar-quoted string, or comment.
        foreach (SqlToken tok in allTokensWithTrivia)
        {
            if (tok.Kind is SqlTokenKind.StringLiteral or SqlTokenKind.DollarQuotedString or SqlTokenKind.Comment)
            {
                if (relCursor > tok.Start && relCursor < tok.End)
                {
                    return EmptyContext(clampedCursor, insideLiteralOrComment: true);
                }

                // Unclosed string/comment extending to end of statement.
                if (relCursor == tok.End && IsUnclosedLiteralOrComment(tok))
                {
                    return EmptyContext(clampedCursor, insideLiteralOrComment: true);
                }
            }
        }

        List<SqlToken> tokens = allTokensWithTrivia.Where(static t => !t.IsTrivia).ToList();

        // Determine prefix and replace span at cursor.
        string prefix = string.Empty;
        int replaceStart = clampedCursor;
        int replaceLength = 0;
        int prefixTokenIdx = -1;

        for (int i = 0; i < tokens.Count; i++)
        {
            SqlToken t = tokens[i];
            if ((t.IsIdentifierLike || t.Kind == SqlTokenKind.Keyword) &&
                relCursor > t.Start && relCursor <= t.End)
            {
                int cutLen = relCursor - t.Start;
                string rawPrefix = t.Text[..cutLen];
                prefix = t.Kind == SqlTokenKind.QuotedIdentifier ? rawPrefix.TrimStart('"') : rawPrefix;
                replaceStart = stmtBaseOffset + t.Start;
                replaceLength = cutLen;
                prefixTokenIdx = i;
                break;
            }
        }

        // Tokens strictly before the cursor (excluding the token currently being typed).
        int cutoffIdx = prefixTokenIdx >= 0
            ? prefixTokenIdx
            : FindFirstTokenStartingAtOrAfter(tokens, relCursor);

        // Detect dot-qualification: e.g. "u." or "u.em" or "public.ord"
        string? dotQualifier = null;
        if (cutoffIdx >= 2 &&
            tokens[cutoffIdx - 1].Kind == SqlTokenKind.Dot &&
            (tokens[cutoffIdx - 2].IsIdentifierLike || tokens[cutoffIdx - 2].Kind == SqlTokenKind.Keyword))
        {
            dotQualifier = tokens[cutoffIdx - 2].UnquotedText;
        }

        // Collect CTEs across the whole statement.
        List<CteDefinition> ctes = ExtractCtes(tokens, snapshot);
        Dictionary<string, CteDefinition> cteMap = new(StringComparer.OrdinalIgnoreCase);
        foreach (CteDefinition cte in ctes)
        {
            cteMap[cte.Name] = cte;
        }

        // Collect table references across the statement (at the same paren depth as cursor, plus outer scope).
        int cursorDepth = ComputeDepthAtIndex(tokens, cutoffIdx);
        List<TableReference> tablesInScope = ExtractTableReferences(tokens, snapshot, cteMap, cursorDepth, prefixTokenIdx);

        // Determine active SQL clause up to cutoffIdx at cursorDepth.
        SqlClause clause = DetectActiveClause(tokens, cutoffIdx, cursorDepth);

        // If we are in ON clause, find the most recently introduced JOIN target before the cursor
        // and optionally the left-hand column of an "=" comparison (e.g. "ON o.user_id = u.").
        TableReference? pendingJoinTable = null;
        string? onLeftQualifier = null;
        string? onLeftColumn = null;

        if (clause == SqlClause.On)
        {
            for (int i = tablesInScope.Count - 1; i >= 0; i--)
            {
                if (tablesInScope[i].TokenIndex < cutoffIdx && tablesInScope[i].IsJoinTarget)
                {
                    pendingJoinTable = tablesInScope[i];
                    break;
                }
            }

            (onLeftQualifier, onLeftColumn) = TryExtractOnEqualsLhs(tokens, cutoffIdx, dotQualifier is not null);
        }

        return new SqlCompletionContext(
            Clause: clause,
            Prefix: prefix,
            ReplaceStart: replaceStart,
            ReplaceLength: replaceLength,
            DotQualifier: dotQualifier,
            InsideLiteralOrComment: false,
            Ctes: ctes,
            TablesInScope: tablesInScope,
            PendingJoinTable: pendingJoinTable,
            OnLeftQualifier: onLeftQualifier,
            OnLeftColumn: onLeftColumn);
    }

    /// <summary>
    /// Scans historical SQL queries and counts how frequently pairs of table names were joined together.
    /// </summary>
    public static IReadOnlyDictionary<(string TableA, string TableB), int> ExtractJoinedTablePairs(
        IEnumerable<string> historicalQueries)
    {
        Dictionary<(string, string), int> counts = [];
        foreach (string sql in historicalQueries)
        {
            if (string.IsNullOrWhiteSpace(sql))
            {
                continue;
            }

            IReadOnlyList<SqlToken> tokens = SqlLexer.Tokenize(sql, includeTrivia: false);
            List<string> tables = [];
            for (int i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].IsKeyword("FROM") || tokens[i].IsKeyword("JOIN"))
                {
                    int next = i + 1;
                    if (next < tokens.Count && tokens[next].IsKeyword("LATERAL"))
                    {
                        next++;
                    }

                    if (next < tokens.Count && tokens[next].IsIdentifierLike)
                    {
                        string name = tokens[next].UnquotedText;
                        if (next + 2 < tokens.Count &&
                            tokens[next + 1].Kind == SqlTokenKind.Dot &&
                            tokens[next + 2].IsIdentifierLike)
                        {
                            name = tokens[next + 2].UnquotedText;
                        }

                        tables.Add(name.ToLowerInvariant());
                    }
                }
            }

            for (int a = 0; a < tables.Count; a++)
            {
                for (int b = a + 1; b < tables.Count; b++)
                {
                    if (tables[a] == tables[b])
                    {
                        continue;
                    }

                    (string, string) key = string.CompareOrdinal(tables[a], tables[b]) <= 0
                        ? (tables[a], tables[b])
                        : (tables[b], tables[a]);
                    counts[key] = counts.TryGetValue(key, out int c) ? c + 1 : 1;
                }
            }
        }

        return counts;
    }

    private static SqlCompletionContext EmptyContext(int cursor, bool insideLiteralOrComment)
        => new(SqlClause.Unknown, string.Empty, cursor, 0, null, insideLiteralOrComment, [], [], null, null, null);

    private static bool IsUnclosedLiteralOrComment(SqlToken tok)
    {
        return tok.Kind switch
        {
            SqlTokenKind.StringLiteral => tok.Text.Length < 2 || tok.Text[^1] != '\'',
            SqlTokenKind.Comment when tok.Text.StartsWith("/*", StringComparison.Ordinal) => !tok.Text.EndsWith("*/", StringComparison.Ordinal),
            SqlTokenKind.Comment when tok.Text.StartsWith("--", StringComparison.Ordinal) => true,
            SqlTokenKind.DollarQuotedString => !HasClosingDollarTag(tok.Text),
            _ => false,
        };
    }

    private static bool HasClosingDollarTag(string text)
    {
        int secondDollar = text.IndexOf('$', 1);
        if (secondDollar < 0)
        {
            return false;
        }

        string tag = text[..(secondDollar + 1)];
        return text.Length >= tag.Length * 2 && text.EndsWith(tag, StringComparison.Ordinal);
    }

    private static int FindFirstTokenStartingAtOrAfter(List<SqlToken> tokens, int relCursor)
    {
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Start >= relCursor)
            {
                return i;
            }
        }

        return tokens.Count;
    }

    private static int ComputeDepthAtIndex(List<SqlToken> tokens, int index)
    {
        int depth = 0;
        for (int i = 0; i < index && i < tokens.Count; i++)
        {
            if (tokens[i].Kind == SqlTokenKind.OpenParen)
            {
                depth++;
            }
            else if (tokens[i].Kind == SqlTokenKind.CloseParen && depth > 0)
            {
                depth--;
            }
        }

        return depth;
    }

    private static List<CteDefinition> ExtractCtes(List<SqlToken> tokens, SchemaSnapshot snapshot)
    {
        List<CteDefinition> ctes = [];
        if (tokens.Count == 0 || !tokens[0].IsKeyword("WITH"))
        {
            return ctes;
        }

        int i = 1;
        if (i < tokens.Count && tokens[i].IsKeyword("RECURSIVE"))
        {
            i++;
        }

        while (i < tokens.Count)
        {
            if (!tokens[i].IsIdentifierLike)
            {
                break;
            }

            string cteName = tokens[i].UnquotedText;
            i++;

            List<string> explicitCols = [];
            if (i < tokens.Count && tokens[i].Kind == SqlTokenKind.OpenParen)
            {
                i++;
                while (i < tokens.Count && tokens[i].Kind != SqlTokenKind.CloseParen)
                {
                    if (tokens[i].IsIdentifierLike)
                    {
                        explicitCols.Add(tokens[i].UnquotedText);
                    }

                    i++;
                }

                if (i < tokens.Count && tokens[i].Kind == SqlTokenKind.CloseParen)
                {
                    i++;
                }
            }

            if (i < tokens.Count && tokens[i].IsKeyword("AS"))
            {
                i++;
            }

            // Optional [NOT] MATERIALIZED
            if (i < tokens.Count && tokens[i].IsKeyword("NOT"))
            {
                i++;
            }

            if (i < tokens.Count && tokens[i].IsKeyword("MATERIALIZED"))
            {
                i++;
            }

            if (i >= tokens.Count || tokens[i].Kind != SqlTokenKind.OpenParen)
            {
                break;
            }

            int bodyStart = i + 1;
            int depth = 1;
            i++;
            while (i < tokens.Count && depth > 0)
            {
                if (tokens[i].Kind == SqlTokenKind.OpenParen)
                {
                    depth++;
                }
                else if (tokens[i].Kind == SqlTokenKind.CloseParen)
                {
                    depth--;
                }

                i++;
            }

            int bodyEnd = depth == 0 ? i - 1 : tokens.Count;
            List<string> columns = explicitCols.Count > 0
                ? explicitCols
                : InferProjectedColumns(tokens, bodyStart, bodyEnd, snapshot);

            ctes.Add(new CteDefinition(cteName, columns));

            if (i < tokens.Count && tokens[i].Kind == SqlTokenKind.Comma)
            {
                i++;
                continue;
            }

            break;
        }

        return ctes;
    }

    private static List<string> InferProjectedColumns(
        List<SqlToken> tokens,
        int start,
        int end,
        SchemaSnapshot snapshot)
    {
        List<string> result = [];
        if (start >= end || !tokens[start].IsKeyword("SELECT"))
        {
            return result;
        }

        int i = start + 1;
        if (i < end && (tokens[i].IsKeyword("DISTINCT") || tokens[i].IsKeyword("ALL")))
        {
            i++;
        }

        // Find matching FROM at relative depth 0 to expand SELECT * if needed.
        int fromIdx = -1;
        int d = 0;
        for (int k = i; k < end; k++)
        {
            if (tokens[k].Kind == SqlTokenKind.OpenParen)
            {
                d++;
            }
            else if (tokens[k].Kind == SqlTokenKind.CloseParen)
            {
                d--;
            }
            else if (d == 0 && tokens[k].IsKeyword("FROM"))
            {
                fromIdx = k;
                break;
            }
        }

        int selectEnd = fromIdx >= 0 ? fromIdx : end;
        int itemStart = i;
        d = 0;

        for (int k = i; k <= selectEnd; k++)
        {
            bool atSplit = k == selectEnd || (d == 0 && tokens[k].Kind == SqlTokenKind.Comma);
            if (!atSplit)
            {
                if (tokens[k].Kind == SqlTokenKind.OpenParen)
                {
                    d++;
                }
                else if (tokens[k].Kind == SqlTokenKind.CloseParen && d > 0)
                {
                    d--;
                }

                continue;
            }

            if (k > itemStart)
            {
                if (k - itemStart == 1 && tokens[itemStart].Text == "*" && fromIdx >= 0 && fromIdx + 1 < end)
                {
                    // Expand SELECT * from first table in FROM clause
                    string? sch = null;
                    string tbl = tokens[fromIdx + 1].UnquotedText;
                    if (fromIdx + 3 < end && tokens[fromIdx + 2].Kind == SqlTokenKind.Dot)
                    {
                        sch = tbl;
                        tbl = tokens[fromIdx + 3].UnquotedText;
                    }

                    TableInfo? info = snapshot.FindTable(sch, tbl);
                    if (info is not null)
                    {
                        foreach (ColumnInfo col in info.Columns)
                        {
                            result.Add(col.Name);
                        }
                    }
                }
                else
                {
                    // Check for explicit "... AS alias" or trailing identifier "u.email" / "email"
                    SqlToken last = tokens[k - 1];
                    if (last.IsIdentifierLike)
                    {
                        result.Add(last.UnquotedText);
                    }
                }
            }

            itemStart = k + 1;
        }

        return result;
    }

    private static List<TableReference> ExtractTableReferences(
        List<SqlToken> tokens,
        SchemaSnapshot snapshot,
        Dictionary<string, CteDefinition> cteMap,
        int targetDepth,
        int prefixTokenIdx)
    {
        List<TableReference> refs = [];
        int depth = 0;

        // Skip leading WITH ... (...) section at depth 0 if targetDepth == 0 so CTE inner tables don't pollute outer scope.
        int i = 0;
        if (targetDepth == 0 && tokens.Count > 0 && tokens[0].IsKeyword("WITH"))
        {
            i = SkipCteSection(tokens);
        }

        for (; i < tokens.Count; i++)
        {
            SqlToken tok = tokens[i];
            if (tok.Kind == SqlTokenKind.OpenParen)
            {
                depth++;
                continue;
            }

            if (tok.Kind == SqlTokenKind.CloseParen)
            {
                if (depth > 0)
                {
                    depth--;
                }

                continue;
            }

            if (depth > targetDepth)
            {
                continue;
            }

            bool isFrom = tok.IsKeyword("FROM");
            bool isJoin = tok.IsKeyword("JOIN");
            bool isUpdate = tok.IsKeyword("UPDATE");
            bool isInto = tok.IsKeyword("INTO");

            if (!isFrom && !isJoin && !isUpdate && !isInto)
            {
                continue;
            }

            int pos = i + 1;
            if (pos < tokens.Count && tokens[pos].IsKeyword("ONLY"))
            {
                pos++;
            }

            if (pos < tokens.Count && tokens[pos].IsKeyword("LATERAL"))
            {
                pos++;
            }

            // Parse one table reference (or comma-separated list for FROM).
            while (pos < tokens.Count)
            {
                if (tokens[pos].Kind == SqlTokenKind.OpenParen)
                {
                    // Subquery in FROM/JOIN: skip balanced parens and capture subquery alias if present.
                    int subDepth = 1;
                    pos++;
                    while (pos < tokens.Count && subDepth > 0)
                    {
                        if (tokens[pos].Kind == SqlTokenKind.OpenParen)
                        {
                            subDepth++;
                        }
                        else if (tokens[pos].Kind == SqlTokenKind.CloseParen)
                        {
                            subDepth--;
                        }

                        pos++;
                    }

                    if (pos < tokens.Count && tokens[pos].IsKeyword("AS"))
                    {
                        pos++;
                    }

                    if (pos < tokens.Count && tokens[pos].IsIdentifierLike)
                    {
                        pos++;
                    }

                    if (isFrom && pos < tokens.Count && tokens[pos].Kind == SqlTokenKind.Comma)
                    {
                        pos++;
                        continue;
                    }

                    break;
                }

                if (!tokens[pos].IsIdentifierLike)
                {
                    break;
                }

                // Do not treat the partially-typed token currently under the cursor as a completed table reference.
                if (pos == prefixTokenIdx)
                {
                    break;
                }

                // Do not treat an incomplete "schema." qualifier (dangling dot) as a table name.
                if (pos + 1 < tokens.Count &&
                    tokens[pos + 1].Kind == SqlTokenKind.Dot &&
                    (pos + 2 >= tokens.Count || pos + 2 == prefixTokenIdx || !tokens[pos + 2].IsIdentifierLike))
                {
                    break;
                }

                int refTokenIdx = pos;
                string? schema = null;
                string tableName = tokens[pos].UnquotedText;
                pos++;

                if (pos + 1 < tokens.Count &&
                    tokens[pos].Kind == SqlTokenKind.Dot &&
                    tokens[pos + 1].IsIdentifierLike)
                {
                    schema = tableName;
                    tableName = tokens[pos + 1].UnquotedText;
                    pos += 2;
                }

                string? alias = null;
                if (pos < tokens.Count && tokens[pos].IsKeyword("AS"))
                {
                    if (pos + 1 < tokens.Count && tokens[pos + 1].IsIdentifierLike && pos + 1 != prefixTokenIdx)
                    {
                        alias = tokens[pos + 1].UnquotedText;
                        pos += 2;
                    }
                    else
                    {
                        pos++;
                    }
                }
                else if (pos < tokens.Count &&
                         pos != prefixTokenIdx &&
                         tokens[pos].IsIdentifierLike &&
                         !NonAliasKeywords.Contains(tokens[pos].Text))
                {
                    alias = tokens[pos].UnquotedText;
                    pos++;
                }

                CteDefinition? resolvedCte = schema is null ? cteMap.GetValueOrDefault(tableName) : null;
                TableInfo? resolvedTable = resolvedCte is null ? snapshot.FindTable(schema, tableName) : null;

                refs.Add(new TableReference(
                    Schema: schema ?? resolvedTable?.Schema,
                    TableName: tableName,
                    Alias: alias,
                    TokenIndex: refTokenIdx,
                    IsJoinTarget: isJoin,
                    ResolvedTable: resolvedTable,
                    ResolvedCte: resolvedCte));

                if (isFrom && pos < tokens.Count && tokens[pos].Kind == SqlTokenKind.Comma)
                {
                    pos++;
                    continue;
                }

                break;
            }
        }

        return refs;
    }

    private static int SkipCteSection(List<SqlToken> tokens)
    {
        int i = 1;
        if (i < tokens.Count && tokens[i].IsKeyword("RECURSIVE"))
        {
            i++;
        }

        while (i < tokens.Count)
        {
            if (!tokens[i].IsIdentifierLike)
            {
                return i;
            }

            i++;
            if (i < tokens.Count && tokens[i].Kind == SqlTokenKind.OpenParen)
            {
                i = SkipBalancedParens(tokens, i);
            }

            if (i < tokens.Count && tokens[i].IsKeyword("AS"))
            {
                i++;
            }

            if (i < tokens.Count && tokens[i].IsKeyword("NOT"))
            {
                i++;
            }

            if (i < tokens.Count && tokens[i].IsKeyword("MATERIALIZED"))
            {
                i++;
            }

            if (i < tokens.Count && tokens[i].Kind == SqlTokenKind.OpenParen)
            {
                i = SkipBalancedParens(tokens, i);
            }
            else
            {
                return i;
            }

            if (i < tokens.Count && tokens[i].Kind == SqlTokenKind.Comma)
            {
                i++;
                continue;
            }

            return i;
        }

        return i;
    }

    private static int SkipBalancedParens(List<SqlToken> tokens, int openIdx)
    {
        int depth = 1;
        int i = openIdx + 1;
        while (i < tokens.Count && depth > 0)
        {
            if (tokens[i].Kind == SqlTokenKind.OpenParen)
            {
                depth++;
            }
            else if (tokens[i].Kind == SqlTokenKind.CloseParen)
            {
                depth--;
            }

            i++;
        }

        return i;
    }

    private static SqlClause DetectActiveClause(List<SqlToken> tokens, int cutoffIdx, int targetDepth)
    {
        int depth = 0;
        SqlClause current = SqlClause.Unknown;

        for (int i = 0; i < cutoffIdx && i < tokens.Count; i++)
        {
            SqlToken tok = tokens[i];
            if (tok.Kind == SqlTokenKind.OpenParen)
            {
                depth++;
                continue;
            }

            if (tok.Kind == SqlTokenKind.CloseParen)
            {
                if (depth > 0)
                {
                    depth--;
                }

                continue;
            }

            if (depth != targetDepth || tok.Kind != SqlTokenKind.Keyword)
            {
                continue;
            }

            if (tok.IsKeyword("SELECT"))
            {
                current = SqlClause.Select;
            }
            else if (tok.IsKeyword("FROM"))
            {
                current = current == SqlClause.DeleteFrom ? SqlClause.DeleteFrom : SqlClause.From;
            }
            else if (tok.IsKeyword("JOIN"))
            {
                current = SqlClause.Join;
            }
            else if (tok.IsKeyword("ON"))
            {
                current = SqlClause.On;
            }
            else if (tok.IsKeyword("WHERE"))
            {
                current = SqlClause.Where;
            }
            else if (tok.IsKeyword("GROUP"))
            {
                current = SqlClause.GroupBy;
            }
            else if (tok.IsKeyword("HAVING"))
            {
                current = SqlClause.Having;
            }
            else if (tok.IsKeyword("ORDER"))
            {
                current = SqlClause.OrderBy;
            }
            else if (tok.IsKeyword("INTO"))
            {
                current = SqlClause.InsertInto;
            }
            else if (tok.IsKeyword("UPDATE"))
            {
                current = SqlClause.Update;
            }
            else if (tok.IsKeyword("SET"))
            {
                current = SqlClause.Set;
            }
            else if (tok.IsKeyword("DELETE"))
            {
                current = SqlClause.DeleteFrom;
            }
            else if (tok.IsKeyword("RETURNING"))
            {
                current = SqlClause.Returning;
            }
        }

        return current;
    }

    private static (string? Qualifier, string? Column) TryExtractOnEqualsLhs(
        List<SqlToken> tokens,
        int cutoffIdx,
        bool hasDotQualifier)
    {
        // Pattern: ... <qual> . <col> = [rhs_qual .]
        int eqSearchEnd = hasDotQualifier ? cutoffIdx - 2 : cutoffIdx;
        if (eqSearchEnd < 4)
        {
            return (null, null);
        }

        int eqIdx = eqSearchEnd - 1;
        if (tokens[eqIdx].Kind != SqlTokenKind.Operator || tokens[eqIdx].Text != "=")
        {
            return (null, null);
        }

        if (eqIdx >= 3 &&
            tokens[eqIdx - 1].IsIdentifierLike &&
            tokens[eqIdx - 2].Kind == SqlTokenKind.Dot &&
            tokens[eqIdx - 3].IsIdentifierLike)
        {
            return (tokens[eqIdx - 3].UnquotedText, tokens[eqIdx - 1].UnquotedText);
        }

        return (null, null);
    }
}
