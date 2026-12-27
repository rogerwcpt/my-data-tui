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

public sealed record InferredColumn(
    string Name,
    string? DataType = null,
    TableInfo? SourceTable = null,
    string? SourceColumn = null);

public sealed record CteDefinition(
    string Name,
    IReadOnlyList<string> Columns,
    IReadOnlyList<InferredColumn>? InferredColumns = null);

public sealed record TableReference(
    string? Schema,
    string TableName,
    string? Alias,
    int TokenIndex,
    bool IsJoinTarget,
    TableInfo? ResolvedTable,
    CteDefinition? ResolvedCte,
    IReadOnlyList<InferredColumn>? DerivedColumns = null,
    bool IsOuterScope = false)
{
    public string EffectiveQualifier => !string.IsNullOrWhiteSpace(Alias) ? Alias : TableName;

    public bool HasResolvedColumns =>
        ResolvedTable is not null ||
        ResolvedCte is not null ||
        (DerivedColumns is not null && DerivedColumns.Count > 0);
}

public sealed record JsonPathCompletionContext(
    string? TableQualifier,
    string ColumnName,
    IReadOnlyList<string> ParentPath,
    bool IsPathArraySyntax,
    bool InsideQuotes);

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
    string? OnLeftColumn,
    JsonPathCompletionContext? JsonContext = null);

/// <summary>
/// Error-tolerant SQL clause detector and scope collector for CTEs, derived tables,
/// correlated subqueries, JSON/JSONB path operators, aliases, and JOIN/ON state.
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
        List<SqlToken> tokens = allTokensWithTrivia.Where(static t => !t.IsTrivia).ToList();

        // Check if cursor sits inside a string literal, dollar-quoted string, or comment.
        SqlToken? containingStringToken = null;
        int containingStringNonTriviaIdx = -1;
        foreach (SqlToken tok in allTokensWithTrivia)
        {
            if (tok.Kind is SqlTokenKind.StringLiteral or SqlTokenKind.DollarQuotedString or SqlTokenKind.Comment)
            {
                bool inside = (relCursor > tok.Start && relCursor < tok.End) ||
                              (relCursor == tok.End && IsUnclosedLiteralOrComment(tok));
                if (!inside)
                {
                    continue;
                }

                if (tok.Kind == SqlTokenKind.StringLiteral)
                {
                    containingStringToken = tok;
                    containingStringNonTriviaIdx = tokens.FindIndex(t => t.Start == tok.Start && t.Length == tok.Length);
                    break;
                }

                return EmptyContext(clampedCursor, insideLiteralOrComment: true);
            }
        }

        // Collect CTEs across the whole statement.
        List<CteDefinition> ctes = ExtractCtes(tokens, snapshot);
        Dictionary<string, CteDefinition> cteMap = new(StringComparer.OrdinalIgnoreCase);
        foreach (CteDefinition cte in ctes)
        {
            cteMap[cte.Name] = cte;
        }

        // If cursor is inside a string literal, check whether it is a JSON/JSONB path literal (-> / ->> / #> / #>> or json_extract).
        if (containingStringToken is SqlToken strTok && containingStringNonTriviaIdx >= 0)
        {
            if (TryAnalyzeJsonStringContext(
                tokens,
                containingStringNonTriviaIdx,
                strTok,
                relCursor,
                stmtBaseOffset,
                out JsonPathCompletionContext? jsonCtx,
                out string jsonPrefix,
                out int jsonReplaceStart,
                out int jsonReplaceLen))
            {
                List<TableReference> jsonScopeTables = ExtractScopedTableReferences(
                    tokens, snapshot, cteMap, containingStringNonTriviaIdx, prefixTokenIdx: -1);

                return new SqlCompletionContext(
                    Clause: DetectActiveClauseInEnclosingScope(tokens, containingStringNonTriviaIdx),
                    Prefix: jsonPrefix,
                    ReplaceStart: jsonReplaceStart,
                    ReplaceLength: jsonReplaceLen,
                    DotQualifier: null,
                    InsideLiteralOrComment: false,
                    Ctes: ctes,
                    TablesInScope: jsonScopeTables,
                    PendingJoinTable: null,
                    OnLeftQualifier: null,
                    OnLeftColumn: null,
                    JsonContext: jsonCtx);
            }

            return EmptyContext(clampedCursor, insideLiteralOrComment: true);
        }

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

        // Check for unquoted JSON operator immediately preceding cursor (e.g. "u.preferences ->> |" or "u.preferences #> |").
        if (TryAnalyzeUnquotedJsonOperatorContext(tokens, cutoffIdx, out JsonPathCompletionContext? unquotedJsonCtx))
        {
            List<TableReference> jsonScopeTables = ExtractScopedTableReferences(
                tokens, snapshot, cteMap, cutoffIdx, prefixTokenIdx);

            return new SqlCompletionContext(
                Clause: DetectActiveClauseInEnclosingScope(tokens, cutoffIdx),
                Prefix: prefix,
                ReplaceStart: replaceStart,
                ReplaceLength: replaceLength,
                DotQualifier: null,
                InsideLiteralOrComment: false,
                Ctes: ctes,
                TablesInScope: jsonScopeTables,
                PendingJoinTable: null,
                OnLeftQualifier: null,
                OnLeftColumn: null,
                JsonContext: unquotedJsonCtx);
        }

        // Detect dot-qualification: e.g. "u." or "u.em" or "public.ord"
        string? dotQualifier = null;
        if (cutoffIdx >= 2 &&
            tokens[cutoffIdx - 1].Kind == SqlTokenKind.Dot &&
            (tokens[cutoffIdx - 2].IsIdentifierLike || tokens[cutoffIdx - 2].Kind == SqlTokenKind.Keyword))
        {
            dotQualifier = tokens[cutoffIdx - 2].UnquotedText;
        }

        // Collect table references across enclosing paren scopes (innermost first, plus outer scopes for correlated subqueries).
        List<TableReference> tablesInScope = ExtractScopedTableReferences(tokens, snapshot, cteMap, cutoffIdx, prefixTokenIdx);

        // Determine active SQL clause up to cutoffIdx inside the innermost enclosing scope.
        SqlClause clause = DetectActiveClauseInEnclosingScope(tokens, cutoffIdx);

        // If we are in ON clause, find the most recently introduced JOIN target before the cursor
        // and optionally the left-hand column of an "=" comparison (e.g. "ON o.user_id = u.").
        TableReference? pendingJoinTable = null;
        string? onLeftQualifier = null;
        string? onLeftColumn = null;

        if (clause == SqlClause.On)
        {
            for (int i = tablesInScope.Count - 1; i >= 0; i--)
            {
                if (!tablesInScope[i].IsOuterScope && tablesInScope[i].TokenIndex < cutoffIdx && tablesInScope[i].IsJoinTarget)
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
            OnLeftColumn: onLeftColumn,
            JsonContext: null);
    }

    /// <summary>
    /// Detects the active function call and 0-based active parameter index around the cursor.
    /// </summary>
    public static (string FunctionName, int ActiveParameterIndex)? FindEnclosingFunctionCall(
        string sql,
        int cursorOffset)
    {
        if (string.IsNullOrEmpty(sql))
        {
            return null;
        }

        int clampedCursor = Math.Clamp(cursorOffset, 0, sql.Length);
        SqlStatementSpan? stmt = SqlStatementSplitter.GetStatementAtCursor(sql, clampedCursor);
        string stmtSql;
        int relCursor;

        if (stmt is not null && clampedCursor >= stmt.Start && clampedCursor <= stmt.End)
        {
            stmtSql = stmt.Text;
            relCursor = clampedCursor - stmt.Start;
        }
        else if (stmt is not null && clampedCursor > stmt.End && !sql[stmt.End..clampedCursor].Contains(';', StringComparison.Ordinal))
        {
            stmtSql = sql[stmt.Start..clampedCursor];
            relCursor = stmtSql.Length;
        }
        else
        {
            return null;
        }

        IReadOnlyList<SqlToken> tokens = SqlLexer.Tokenize(stmtSql, includeTrivia: false);
        int cutoff = tokens.Count;
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Start >= relCursor)
            {
                cutoff = i;
                break;
            }
        }

        // Walk backwards from cutoff tracking balanced parens to find the innermost open call paren.
        int depth = 0;
        int commasAtCurrentDepth = 0;
        for (int i = cutoff - 1; i >= 0; i--)
        {
            SqlToken tok = tokens[i];
            if (tok.Kind == SqlTokenKind.CloseParen)
            {
                depth++;
                continue;
            }

            if (tok.Kind == SqlTokenKind.OpenParen)
            {
                if (depth > 0)
                {
                    depth--;
                    continue;
                }

                // Check if token immediately before '(' is a function name (identifier or keyword like LEFT/RIGHT/CAST/EXTRACT/REPLACE).
                if (i > 0 && (tokens[i - 1].IsIdentifierLike || tokens[i - 1].Kind == SqlTokenKind.Keyword))
                {
                    string candidate = tokens[i - 1].UnquotedText;
                    if (!IsNonFunctionParenKeyword(candidate))
                    {
                        return (candidate, commasAtCurrentDepth);
                    }
                }

                // This '(' belongs to a subquery or grouping expression; keep looking outward only if needed.
                return null;
            }

            if (depth == 0 && tok.Kind == SqlTokenKind.Comma)
            {
                commasAtCurrentDepth++;
            }
        }

        return null;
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

    private static bool IsNonFunctionParenKeyword(string word)
    {
        return word.Equals("IN", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("EXISTS", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("WHERE", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("FROM", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("JOIN", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("ON", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("AND", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("OR", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("NOT", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("AS", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("VALUES", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("OVER", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("SELECT", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("USING", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryAnalyzeJsonStringContext(
        List<SqlToken> tokens,
        int strTokenIdx,
        SqlToken strTok,
        int relCursor,
        int stmtBaseOffset,
        out JsonPathCompletionContext? jsonCtx,
        out string prefix,
        out int replaceStart,
        out int replaceLen)
    {
        jsonCtx = null;
        prefix = string.Empty;
        replaceStart = stmtBaseOffset + relCursor;
        replaceLen = 0;

        int contentStartRel = strTok.Start + 1;
        if (strTok.Text.Length >= 2 && (strTok.Text[0] == 'E' || strTok.Text[0] == 'e') && strTok.Text[1] == '\'')
        {
            contentStartRel = strTok.Start + 2;
        }

        if (relCursor < contentStartRel)
        {
            return false;
        }

        int typedLen = Math.Max(0, relCursor - contentStartRel);
        int maxContentLen = Math.Max(0, strTok.Text.Length - (contentStartRel - strTok.Start));
        string typed = strTok.Text.Substring(contentStartRel - strTok.Start, Math.Min(typedLen, maxContentLen));

        // Case 1: PostgreSQL operators ->, ->>, #>, #>>
        if (strTokenIdx > 0 && IsJsonOperator(tokens[strTokenIdx - 1]))
        {
            string op = tokens[strTokenIdx - 1].Text;
            bool isPathArray = op is "#>" or "#>>";

            if (!TryExtractJsonBaseAndChain(tokens, strTokenIdx - 1, out string? tableQual, out string columnName, out List<string> parentPath))
            {
                return false;
            }

            if (isPathArray)
            {
                // Format: '{notifications,em'
                string stripped = typed.StartsWith('{') ? typed[1..] : typed;
                int lastComma = stripped.LastIndexOf(',');
                if (lastComma >= 0)
                {
                    string prior = stripped[..lastComma];
                    foreach (string seg in prior.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    {
                        parentPath.Add(seg.Trim('"'));
                    }

                    prefix = stripped[(lastComma + 1)..].TrimStart();
                    int leadingSpaces = stripped[(lastComma + 1)..].Length - prefix.Length;
                    int braceOffset = typed.StartsWith('{') ? 1 : 0;
                    replaceStart = stmtBaseOffset + contentStartRel + braceOffset + lastComma + 1 + leadingSpaces;
                    replaceLen = prefix.Length;
                }
                else
                {
                    prefix = stripped.TrimStart();
                    int braceOffset = typed.StartsWith('{') ? 1 : 0;
                    int leadingSpaces = stripped.Length - prefix.Length;
                    replaceStart = stmtBaseOffset + contentStartRel + braceOffset + leadingSpaces;
                    replaceLen = prefix.Length;
                }
            }
            else
            {
                prefix = typed;
                replaceStart = stmtBaseOffset + contentStartRel;
                replaceLen = typed.Length;
            }

            jsonCtx = new JsonPathCompletionContext(
                TableQualifier: tableQual,
                ColumnName: columnName,
                ParentPath: parentPath,
                IsPathArraySyntax: isPathArray,
                InsideQuotes: true);
            return true;
        }

        // Case 2: SQLite json_extract(col, '$.a.b')
        if (strTokenIdx >= 4 &&
            tokens[strTokenIdx - 1].Kind == SqlTokenKind.Comma &&
            TryMatchJsonExtractCall(tokens, strTokenIdx - 2, out string? sqTableQual, out string sqColName))
        {
            List<string> parentPath = [];
            string pathText = typed;
            int prefixOffsetInTyped = 0;

            if (pathText.StartsWith("$.", StringComparison.Ordinal))
            {
                pathText = pathText[2..];
                prefixOffsetInTyped = 2;
            }
            else if (pathText.StartsWith('$'))
            {
                pathText = pathText[1..];
                prefixOffsetInTyped = 1;
            }

            int lastDot = pathText.LastIndexOf('.');
            if (lastDot >= 0)
            {
                string prior = pathText[..lastDot];
                foreach (string seg in prior.Split('.', StringSplitOptions.RemoveEmptyEntries))
                {
                    parentPath.Add(seg);
                }

                prefix = pathText[(lastDot + 1)..];
                replaceStart = stmtBaseOffset + contentStartRel + prefixOffsetInTyped + lastDot + 1;
                replaceLen = prefix.Length;
            }
            else
            {
                prefix = pathText;
                replaceStart = stmtBaseOffset + contentStartRel + prefixOffsetInTyped;
                replaceLen = prefix.Length;
            }

            jsonCtx = new JsonPathCompletionContext(
                TableQualifier: sqTableQual,
                ColumnName: sqColName,
                ParentPath: parentPath,
                IsPathArraySyntax: false,
                InsideQuotes: true);
            return true;
        }

        return false;
    }

    private static bool TryAnalyzeUnquotedJsonOperatorContext(
        List<SqlToken> tokens,
        int cutoffIdx,
        out JsonPathCompletionContext? jsonCtx)
    {
        jsonCtx = null;
        if (cutoffIdx < 2 || !IsJsonOperator(tokens[cutoffIdx - 1]))
        {
            return false;
        }

        string op = tokens[cutoffIdx - 1].Text;
        bool isPathArray = op is "#>" or "#>>";

        if (!TryExtractJsonBaseAndChain(tokens, cutoffIdx - 1, out string? tableQual, out string columnName, out List<string> parentPath))
        {
            return false;
        }

        jsonCtx = new JsonPathCompletionContext(
            TableQualifier: tableQual,
            ColumnName: columnName,
            ParentPath: parentPath,
            IsPathArraySyntax: isPathArray,
            InsideQuotes: false);
        return true;
    }

    private static bool TryExtractJsonBaseAndChain(
        List<SqlToken> tokens,
        int operatorIdx,
        out string? tableQualifier,
        out string columnName,
        out List<string> parentPath)
    {
        tableQualifier = null;
        columnName = string.Empty;
        parentPath = [];

        int idx = operatorIdx - 1;
        List<string> reversedSegments = [];

        // Walk backward across chained "-> 'key'" / "->> 'key'" hops.
        while (idx >= 2 &&
               tokens[idx].Kind == SqlTokenKind.StringLiteral &&
               IsJsonOperator(tokens[idx - 1]))
        {
            string keyText = UnquoteSingleQuoted(tokens[idx].Text);
            if (!string.IsNullOrEmpty(keyText))
            {
                reversedSegments.Add(keyText);
            }

            idx -= 2;
        }

        if (idx < 0 || !tokens[idx].IsIdentifierLike)
        {
            return false;
        }

        columnName = tokens[idx].UnquotedText;
        if (idx >= 2 &&
            tokens[idx - 1].Kind == SqlTokenKind.Dot &&
            tokens[idx - 2].IsIdentifierLike)
        {
            tableQualifier = tokens[idx - 2].UnquotedText;
        }

        reversedSegments.Reverse();
        parentPath = reversedSegments;
        return true;
    }

    private static bool TryMatchJsonExtractCall(
        List<SqlToken> tokens,
        int colEndIdx,
        out string? tableQualifier,
        out string columnName)
    {
        tableQualifier = null;
        columnName = string.Empty;

        if (colEndIdx < 2 || !tokens[colEndIdx].IsIdentifierLike)
        {
            return false;
        }

        columnName = tokens[colEndIdx].UnquotedText;
        int openParenIdx = colEndIdx - 1;
        if (colEndIdx >= 3 &&
            tokens[colEndIdx - 1].Kind == SqlTokenKind.Dot &&
            tokens[colEndIdx - 2].IsIdentifierLike)
        {
            tableQualifier = tokens[colEndIdx - 2].UnquotedText;
            openParenIdx = colEndIdx - 3;
        }

        if (openParenIdx < 1 || tokens[openParenIdx].Kind != SqlTokenKind.OpenParen)
        {
            return false;
        }

        string fnName = tokens[openParenIdx - 1].UnquotedText;
        return fnName.Equals("json_extract", StringComparison.OrdinalIgnoreCase) ||
               fnName.Equals("json_type", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsJsonOperator(SqlToken tok)
        => tok.Kind == SqlTokenKind.Operator && tok.Text is "->" or "->>" or "#>" or "#>>";

    private static string UnquoteSingleQuoted(string literal)
    {
        if (literal.Length >= 2 && literal[0] == '\'' && literal[^1] == '\'')
        {
            return literal[1..^1].Replace("''", "'", StringComparison.Ordinal);
        }

        return literal.Trim('\'');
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

    /// <summary>
    /// Computes the chain of enclosing scopes from innermost to outermost containing cutoffIdx.
    /// </summary>
    private static List<(int Start, int End)> ComputeEnclosingScopes(List<SqlToken> tokens, int cutoffIdx)
    {
        Stack<int> openStack = new();
        List<(int Start, int End)> enclosing = [];

        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Kind == SqlTokenKind.OpenParen)
            {
                openStack.Push(i);
            }
            else if (tokens[i].Kind == SqlTokenKind.CloseParen && openStack.Count > 0)
            {
                int openIdx = openStack.Pop();
                if (openIdx < cutoffIdx && cutoffIdx <= i)
                {
                    enclosing.Add((openIdx + 1, i));
                }
            }
        }

        // Any still-open parens before cutoffIdx extend to end of tokens.
        while (openStack.Count > 0)
        {
            int openIdx = openStack.Pop();
            if (openIdx < cutoffIdx)
            {
                enclosing.Add((openIdx + 1, tokens.Count));
            }
        }

        // Add outermost root statement scope.
        enclosing.Add((0, tokens.Count));

        // Sort from innermost (smallest span) to outermost (largest span).
        enclosing.Sort(static (a, b) => (a.End - a.Start).CompareTo(b.End - b.Start));
        return enclosing;
    }

    private static List<TableReference> ExtractScopedTableReferences(
        List<SqlToken> tokens,
        SchemaSnapshot snapshot,
        Dictionary<string, CteDefinition> cteMap,
        int cutoffIdx,
        int prefixTokenIdx)
    {
        List<(int Start, int End)> scopes = ComputeEnclosingScopes(tokens, cutoffIdx);
        List<TableReference> result = [];
        HashSet<string> seenQualifiers = new(StringComparer.OrdinalIgnoreCase);

        int cteSectionEnd = tokens.Count > 0 && tokens[0].IsKeyword("WITH")
            ? SkipCteSection(tokens)
            : 0;

        for (int sIdx = 0; sIdx < scopes.Count; sIdx++)
        {
            (int start, int end) = scopes[sIdx];
            bool isOuter = sIdx > 0;

            // At root scope (0, tokens.Count), skip the leading WITH ... (...) CTE definitions.
            int effectiveStart = start == 0 && end == tokens.Count && cteSectionEnd > 0
                ? cteSectionEnd
                : start;

            // Skip root scope if the cursor itself is inside one of the CTE definitions.
            if (isOuter && start == 0 && end == tokens.Count && cteSectionEnd > 0 && cutoffIdx < cteSectionEnd)
            {
                continue;
            }

            List<TableReference> scopeRefs = ExtractTableReferencesInRange(
                tokens,
                effectiveStart,
                end,
                snapshot,
                cteMap,
                prefixTokenIdx,
                isOuterScope: isOuter);

            foreach (TableReference r in scopeRefs)
            {
                // Inner-scope aliases shadow outer-scope aliases with the same qualifier.
                if (!isOuter || seenQualifiers.Add(r.EffectiveQualifier))
                {
                    if (!isOuter)
                    {
                        seenQualifiers.Add(r.EffectiveQualifier);
                    }

                    result.Add(r);
                }
            }
        }

        return result;
    }

    private static List<CteDefinition> ExtractCtes(List<SqlToken> tokens, SchemaSnapshot snapshot)
    {
        List<CteDefinition> ctes = [];
        if (tokens.Count == 0 || !tokens[0].IsKeyword("WITH"))
        {
            return ctes;
        }

        Dictionary<string, CteDefinition> progressiveCteMap = new(StringComparer.OrdinalIgnoreCase);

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
            IReadOnlyList<InferredColumn> inferred = explicitCols.Count > 0
                ? explicitCols.Select(static c => new InferredColumn(c)).ToList()
                : InferProjectedColumns(tokens, bodyStart, bodyEnd, snapshot, progressiveCteMap);

            List<string> colNames = inferred.Select(static c => c.Name).ToList();
            CteDefinition def = new(cteName, colNames, inferred);
            ctes.Add(def);
            progressiveCteMap[cteName] = def;

            if (i < tokens.Count && tokens[i].Kind == SqlTokenKind.Comma)
            {
                i++;
                continue;
            }

            break;
        }

        return ctes;
    }

    private static List<InferredColumn> InferProjectedColumns(
        List<SqlToken> tokens,
        int start,
        int end,
        SchemaSnapshot snapshot,
        Dictionary<string, CteDefinition> cteMap,
        int recursionDepth = 0)
    {
        List<InferredColumn> result = [];
        if (recursionDepth > 6 || start >= end)
        {
            return result;
        }

        int selectIdx = start;
        if (tokens[selectIdx].IsKeyword("WITH"))
        {
            selectIdx = SkipCteSectionFrom(tokens, selectIdx, end);
        }

        if (selectIdx >= end || !tokens[selectIdx].IsKeyword("SELECT"))
        {
            return result;
        }

        int i = selectIdx + 1;
        if (i < end && (tokens[i].IsKeyword("DISTINCT") || tokens[i].IsKeyword("ALL")))
        {
            i++;
        }

        // Find matching FROM at relative depth 0.
        int fromIdx = -1;
        int d = 0;
        for (int k = i; k < end; k++)
        {
            if (tokens[k].Kind == SqlTokenKind.OpenParen)
            {
                d++;
            }
            else if (tokens[k].Kind == SqlTokenKind.CloseParen && d > 0)
            {
                d--;
            }
            else if (d == 0 && tokens[k].IsKeyword("FROM"))
            {
                fromIdx = k;
                break;
            }
        }

        // Collect inner table references so we can resolve types, u.*, and *.
        List<TableReference> innerRefs = fromIdx >= 0
            ? ExtractTableReferencesInRange(tokens, fromIdx, end, snapshot, cteMap, prefixTokenIdx: -1, isOuterScope: false, recursionDepth + 1)
            : [];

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
                int itemLen = k - itemStart;

                // SELECT *
                if (itemLen == 1 && tokens[itemStart].Text == "*")
                {
                    foreach (TableReference r in innerRefs)
                    {
                        AppendColumnsFromTableRef(r, result);
                    }
                }
                // SELECT alias.*
                else if (itemLen == 3 &&
                         tokens[itemStart].IsIdentifierLike &&
                         tokens[itemStart + 1].Kind == SqlTokenKind.Dot &&
                         tokens[itemStart + 2].Text == "*")
                {
                    string qual = tokens[itemStart].UnquotedText;
                    TableReference? matched = FindTableRefByQualifier(innerRefs, qual);
                    if (matched is not null)
                    {
                        AppendColumnsFromTableRef(matched, result);
                    }
                }
                else
                {
                    // Check for explicit "... AS alias" or implicit trailing alias or "qual.col" or "col"
                    SqlToken last = tokens[k - 1];
                    if (last.IsIdentifierLike)
                    {
                        string outputName = last.UnquotedText;
                        (string? dataType, TableInfo? srcTable, string? srcCol) = ResolveProjectionMetadata(
                            tokens, itemStart, k, innerRefs);
                        result.Add(new InferredColumn(outputName, dataType, srcTable, srcCol));
                    }
                }
            }

            itemStart = k + 1;
        }

        return result;
    }

    private static (string? DataType, TableInfo? SourceTable, string? SourceColumn) ResolveProjectionMetadata(
        List<SqlToken> tokens,
        int itemStart,
        int itemEnd,
        List<TableReference> innerRefs)
    {
        // Strip trailing "AS alias" or trailing bare alias if expression is "qual.col alias"
        int exprEnd = itemEnd;
        if (exprEnd - itemStart >= 3 && tokens[exprEnd - 2].IsKeyword("AS"))
        {
            exprEnd -= 2;
        }
        else if (exprEnd - itemStart == 4 &&
                 tokens[itemStart].IsIdentifierLike &&
                 tokens[itemStart + 1].Kind == SqlTokenKind.Dot &&
                 tokens[itemStart + 2].IsIdentifierLike &&
                 tokens[itemStart + 3].IsIdentifierLike)
        {
            exprEnd = itemStart + 3;
        }
        else if (exprEnd - itemStart == 2 &&
                 tokens[itemStart].IsIdentifierLike &&
                 tokens[itemStart + 1].IsIdentifierLike)
        {
            exprEnd = itemStart + 1;
        }

        int exprLen = exprEnd - itemStart;
        if (exprLen == 3 &&
            tokens[itemStart].IsIdentifierLike &&
            tokens[itemStart + 1].Kind == SqlTokenKind.Dot &&
            tokens[itemStart + 2].IsIdentifierLike)
        {
            string qual = tokens[itemStart].UnquotedText;
            string colName = tokens[itemStart + 2].UnquotedText;
            TableReference? r = FindTableRefByQualifier(innerRefs, qual);
            return LookupColumnMetadata(r, colName);
        }

        if (exprLen == 1 && tokens[itemStart].IsIdentifierLike)
        {
            string colName = tokens[itemStart].UnquotedText;
            foreach (TableReference r in innerRefs)
            {
                (string? dt, TableInfo? st, string? sc) = LookupColumnMetadata(r, colName);
                if (dt is not null || st is not null)
                {
                    return (dt, st, sc);
                }
            }
        }

        return (null, null, null);
    }

    private static (string? DataType, TableInfo? SourceTable, string? SourceColumn) LookupColumnMetadata(
        TableReference? tableRef,
        string colName)
    {
        if (tableRef is null)
        {
            return (null, null, null);
        }

        if (tableRef.ResolvedTable is TableInfo tbl)
        {
            ColumnInfo? col = tbl.FindColumn(colName);
            if (col is not null)
            {
                return (col.DataType, tbl, col.Name);
            }
        }
        else if (tableRef.DerivedColumns is not null)
        {
            InferredColumn? col = tableRef.DerivedColumns.FirstOrDefault(c =>
                c.Name.Equals(colName, StringComparison.OrdinalIgnoreCase));
            if (col is not null)
            {
                return (col.DataType, col.SourceTable, col.SourceColumn);
            }
        }
        else if (tableRef.ResolvedCte?.InferredColumns is not null)
        {
            InferredColumn? col = tableRef.ResolvedCte.InferredColumns.FirstOrDefault(c =>
                c.Name.Equals(colName, StringComparison.OrdinalIgnoreCase));
            if (col is not null)
            {
                return (col.DataType, col.SourceTable, col.SourceColumn);
            }
        }

        return (null, null, null);
    }

    private static void AppendColumnsFromTableRef(TableReference r, List<InferredColumn> target)
    {
        if (r.ResolvedTable is TableInfo tbl)
        {
            foreach (ColumnInfo col in tbl.Columns)
            {
                target.Add(new InferredColumn(col.Name, col.DataType, tbl, col.Name));
            }
        }
        else if (r.DerivedColumns is not null)
        {
            target.AddRange(r.DerivedColumns);
        }
        else if (r.ResolvedCte is CteDefinition cte)
        {
            if (cte.InferredColumns is not null)
            {
                target.AddRange(cte.InferredColumns);
            }
            else
            {
                foreach (string c in cte.Columns)
                {
                    target.Add(new InferredColumn(c));
                }
            }
        }
    }

    private static TableReference? FindTableRefByQualifier(List<TableReference> refs, string qualifier)
        => refs.FirstOrDefault(r =>
            (r.Alias is not null && r.Alias.Equals(qualifier, StringComparison.OrdinalIgnoreCase)) ||
            r.TableName.Equals(qualifier, StringComparison.OrdinalIgnoreCase));

    private static List<TableReference> ExtractTableReferencesInRange(
        List<SqlToken> tokens,
        int rangeStart,
        int rangeEnd,
        SchemaSnapshot snapshot,
        Dictionary<string, CteDefinition> cteMap,
        int prefixTokenIdx,
        bool isOuterScope,
        int recursionDepth = 0)
    {
        List<TableReference> refs = [];
        int depth = 0;

        for (int i = rangeStart; i < rangeEnd; i++)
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

            if (depth != 0)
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
            if (pos < rangeEnd && tokens[pos].IsKeyword("ONLY"))
            {
                pos++;
            }

            if (pos < rangeEnd && tokens[pos].IsKeyword("LATERAL"))
            {
                pos++;
            }

            // Parse one table reference or derived table (or comma-separated list for FROM).
            while (pos < rangeEnd)
            {
                if (tokens[pos].Kind == SqlTokenKind.OpenParen)
                {
                    // Derived table: FROM (SELECT ...) [AS] alias
                    int subStart = pos + 1;
                    int subDepth = 1;
                    pos++;
                    while (pos < rangeEnd && subDepth > 0)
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

                    int subEnd = subDepth == 0 ? pos - 1 : rangeEnd;
                    int aliasTokenIdx = pos;
                    string? derivedAlias = null;

                    if (pos < rangeEnd && tokens[pos].IsKeyword("AS"))
                    {
                        pos++;
                    }

                    if (pos < rangeEnd &&
                        pos != prefixTokenIdx &&
                        tokens[pos].IsIdentifierLike &&
                        !NonAliasKeywords.Contains(tokens[pos].Text))
                    {
                        aliasTokenIdx = pos;
                        derivedAlias = tokens[pos].UnquotedText;
                        pos++;
                    }

                    if (!string.IsNullOrEmpty(derivedAlias) && subStart < subEnd)
                    {
                        IReadOnlyList<InferredColumn> derivedCols = InferProjectedColumns(
                            tokens, subStart, subEnd, snapshot, cteMap, recursionDepth + 1);
                        refs.Add(new TableReference(
                            Schema: null,
                            TableName: derivedAlias,
                            Alias: derivedAlias,
                            TokenIndex: aliasTokenIdx,
                            IsJoinTarget: isJoin,
                            ResolvedTable: null,
                            ResolvedCte: null,
                            DerivedColumns: derivedCols,
                            IsOuterScope: isOuterScope));
                    }

                    if (isFrom && pos < rangeEnd && tokens[pos].Kind == SqlTokenKind.Comma)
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

                if (pos == prefixTokenIdx)
                {
                    break;
                }

                if (pos + 1 < rangeEnd &&
                    tokens[pos + 1].Kind == SqlTokenKind.Dot &&
                    (pos + 2 >= rangeEnd || pos + 2 == prefixTokenIdx || !tokens[pos + 2].IsIdentifierLike))
                {
                    break;
                }

                int refTokenIdx = pos;
                string? schema = null;
                string tableName = tokens[pos].UnquotedText;
                pos++;

                if (pos + 1 < rangeEnd &&
                    tokens[pos].Kind == SqlTokenKind.Dot &&
                    tokens[pos + 1].IsIdentifierLike)
                {
                    schema = tableName;
                    tableName = tokens[pos + 1].UnquotedText;
                    pos += 2;
                }

                string? alias = null;
                if (pos < rangeEnd && tokens[pos].IsKeyword("AS"))
                {
                    if (pos + 1 < rangeEnd && tokens[pos + 1].IsIdentifierLike && pos + 1 != prefixTokenIdx)
                    {
                        alias = tokens[pos + 1].UnquotedText;
                        pos += 2;
                    }
                    else
                    {
                        pos++;
                    }
                }
                else if (pos < rangeEnd &&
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
                    ResolvedCte: resolvedCte,
                    DerivedColumns: null,
                    IsOuterScope: isOuterScope));

                if (isFrom && pos < rangeEnd && tokens[pos].Kind == SqlTokenKind.Comma)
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
        => SkipCteSectionFrom(tokens, 0, tokens.Count);

    private static int SkipCteSectionFrom(List<SqlToken> tokens, int startIdx, int endIdx)
    {
        int i = startIdx + 1;
        if (i < endIdx && tokens[i].IsKeyword("RECURSIVE"))
        {
            i++;
        }

        while (i < endIdx)
        {
            if (!tokens[i].IsIdentifierLike)
            {
                return i;
            }

            i++;
            if (i < endIdx && tokens[i].Kind == SqlTokenKind.OpenParen)
            {
                i = SkipBalancedParens(tokens, i, endIdx);
            }

            if (i < endIdx && tokens[i].IsKeyword("AS"))
            {
                i++;
            }

            if (i < endIdx && tokens[i].IsKeyword("NOT"))
            {
                i++;
            }

            if (i < endIdx && tokens[i].IsKeyword("MATERIALIZED"))
            {
                i++;
            }

            if (i < endIdx && tokens[i].Kind == SqlTokenKind.OpenParen)
            {
                i = SkipBalancedParens(tokens, i, endIdx);
            }
            else
            {
                return i;
            }

            if (i < endIdx && tokens[i].Kind == SqlTokenKind.Comma)
            {
                i++;
                continue;
            }

            return i;
        }

        return i;
    }

    private static int SkipBalancedParens(List<SqlToken> tokens, int openIdx, int limit)
    {
        int depth = 1;
        int i = openIdx + 1;
        while (i < limit && depth > 0)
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

    private static SqlClause DetectActiveClauseInEnclosingScope(List<SqlToken> tokens, int cutoffIdx)
    {
        List<(int Start, int End)> scopes = ComputeEnclosingScopes(tokens, cutoffIdx);
        (int scopeStart, int _) = scopes[0];
        int depth = 0;
        SqlClause current = SqlClause.Unknown;

        for (int i = scopeStart; i < cutoffIdx && i < tokens.Count; i++)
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

            if (depth != 0 || tok.Kind != SqlTokenKind.Keyword)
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

        // If inside a parenthesized expression that doesn't start a SELECT (e.g. WHERE (u.id = 1 AND ...)),
        // fall back to outer scope's active clause.
        if (current == SqlClause.Unknown && scopes.Count > 1)
        {
            return DetectActiveClauseAtScopeIndex(tokens, cutoffIdx, scopes, 1);
        }

        return current;
    }

    private static SqlClause DetectActiveClauseAtScopeIndex(
        List<SqlToken> tokens,
        int cutoffIdx,
        List<(int Start, int End)> scopes,
        int scopeIdx)
    {
        if (scopeIdx >= scopes.Count)
        {
            return SqlClause.Unknown;
        }

        (int scopeStart, int _) = scopes[scopeIdx];
        int depth = 0;
        SqlClause current = SqlClause.Unknown;

        for (int i = scopeStart; i < cutoffIdx && i < tokens.Count; i++)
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

            if (depth != 0 || tok.Kind != SqlTokenKind.Keyword)
            {
                continue;
            }

            if (tok.IsKeyword("SELECT")) current = SqlClause.Select;
            else if (tok.IsKeyword("FROM")) current = current == SqlClause.DeleteFrom ? SqlClause.DeleteFrom : SqlClause.From;
            else if (tok.IsKeyword("JOIN")) current = SqlClause.Join;
            else if (tok.IsKeyword("ON")) current = SqlClause.On;
            else if (tok.IsKeyword("WHERE")) current = SqlClause.Where;
            else if (tok.IsKeyword("GROUP")) current = SqlClause.GroupBy;
            else if (tok.IsKeyword("HAVING")) current = SqlClause.Having;
            else if (tok.IsKeyword("ORDER")) current = SqlClause.OrderBy;
            else if (tok.IsKeyword("INTO")) current = SqlClause.InsertInto;
            else if (tok.IsKeyword("UPDATE")) current = SqlClause.Update;
            else if (tok.IsKeyword("SET")) current = SqlClause.Set;
            else if (tok.IsKeyword("DELETE")) current = SqlClause.DeleteFrom;
            else if (tok.IsKeyword("RETURNING")) current = SqlClause.Returning;
        }

        return current == SqlClause.Unknown && scopeIdx + 1 < scopes.Count
            ? DetectActiveClauseAtScopeIndex(tokens, cutoffIdx, scopes, scopeIdx + 1)
            : current;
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
