namespace MyDb.Completion;

public enum SqlTokenKind
{
    Keyword,
    Identifier,
    QuotedIdentifier,
    StringLiteral,
    DollarQuotedString,
    Number,
    Dot,
    Comma,
    Semicolon,
    OpenParen,
    CloseParen,
    TypeCast,
    Operator,
    Parameter,
    Whitespace,
    Comment,
    Unknown,
}

public readonly record struct SqlToken(
    SqlTokenKind Kind,
    int Start,
    int Length,
    string Text)
{
    public int End => Start + Length;

    public bool IsTrivia => Kind is SqlTokenKind.Whitespace or SqlTokenKind.Comment;

    public bool IsIdentifierLike => Kind is SqlTokenKind.Identifier or SqlTokenKind.QuotedIdentifier;

    public string UnquotedText
    {
        get
        {
            if (Kind == SqlTokenKind.QuotedIdentifier && Text.Length >= 2 && Text[0] == '"' && Text[^1] == '"')
            {
                return Text[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal);
            }

            if (Kind == SqlTokenKind.QuotedIdentifier && Text.Length >= 1 && Text[0] == '"')
            {
                return Text[1..].Replace("\"\"", "\"", StringComparison.Ordinal);
            }

            return Text;
        }
    }

    public bool IsKeyword(string keyword)
        => Kind == SqlTokenKind.Keyword && Text.Equals(keyword, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Error-tolerant PostgreSQL SQL lexer supporting dollar-quoting, nested block comments,
/// quoted identifiers, type casts, and incomplete mid-keystroke input.
/// </summary>
public static class SqlLexer
{
    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "DISTINCT", "ALL", "FROM", "WHERE", "GROUP", "BY", "HAVING", "ORDER",
        "ASC", "DESC", "NULLS", "FIRST", "LAST", "LIMIT", "OFFSET", "FETCH", "NEXT", "ROWS", "ONLY",
        "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "OUTER", "CROSS", "NATURAL", "LATERAL", "ON", "USING",
        "AS", "AND", "OR", "NOT", "IN", "IS", "NULL", "TRUE", "FALSE", "BETWEEN", "LIKE", "ILIKE", "SIMILAR", "TO",
        "CASE", "WHEN", "THEN", "ELSE", "END", "CAST", "EXISTS", "ANY", "SOME",
        "WITH", "RECURSIVE", "MATERIALIZED",
        "UNION", "INTERSECT", "EXCEPT",
        "INSERT", "INTO", "VALUES", "DEFAULT", "CONFLICT", "DO", "NOTHING",
        "UPDATE", "SET", "DELETE", "RETURNING",
        "CREATE", "ALTER", "DROP", "TRUNCATE", "TABLE", "VIEW", "INDEX", "SCHEMA", "DATABASE",
        "PRIMARY", "KEY", "FOREIGN", "REFERENCES", "UNIQUE", "CONSTRAINT", "CHECK",
        "BEGIN", "COMMIT", "ROLLBACK", "TRANSACTION", "SAVEPOINT", "EXPLAIN", "ANALYZE", "SHOW",
        "OVER", "PARTITION", "WINDOW", "FILTER", "WITHIN", "FOR", "SHARE", "NOWAIT", "SKIP", "LOCKED",
    };

    public static bool IsKeywordText(string text) => Keywords.Contains(text);

    public static IReadOnlyList<SqlToken> Tokenize(string sql, bool includeTrivia = false)
    {
        if (string.IsNullOrEmpty(sql))
        {
            return [];
        }

        List<SqlToken> tokens = new(Math.Max(16, sql.Length / 4));
        int i = 0;
        int len = sql.Length;

        while (i < len)
        {
            char c = sql[i];

            // Whitespace
            if (char.IsWhiteSpace(c))
            {
                int start = i;
                while (i < len && char.IsWhiteSpace(sql[i]))
                {
                    i++;
                }

                if (includeTrivia)
                {
                    tokens.Add(new SqlToken(SqlTokenKind.Whitespace, start, i - start, sql[start..i]));
                }

                continue;
            }

            // Line comment --
            if (c == '-' && i + 1 < len && sql[i + 1] == '-')
            {
                int start = i;
                i += 2;
                while (i < len && sql[i] != '\n')
                {
                    i++;
                }

                if (includeTrivia)
                {
                    tokens.Add(new SqlToken(SqlTokenKind.Comment, start, i - start, sql[start..i]));
                }

                continue;
            }

            // Nested block comment /* ... */
            if (c == '/' && i + 1 < len && sql[i + 1] == '*')
            {
                int start = i;
                int depth = 1;
                i += 2;
                while (i < len && depth > 0)
                {
                    if (sql[i] == '/' && i + 1 < len && sql[i + 1] == '*')
                    {
                        depth++;
                        i += 2;
                    }
                    else if (sql[i] == '*' && i + 1 < len && sql[i + 1] == '/')
                    {
                        depth--;
                        i += 2;
                    }
                    else
                    {
                        i++;
                    }
                }

                if (includeTrivia)
                {
                    tokens.Add(new SqlToken(SqlTokenKind.Comment, start, i - start, sql[start..i]));
                }

                continue;
            }

            // Single-quoted string or E'...' escape string
            if (c == '\'' || ((c == 'E' || c == 'e') && i + 1 < len && sql[i + 1] == '\''))
            {
                int start = i;
                bool isEscape = c is 'E' or 'e';
                i += isEscape ? 2 : 1;
                while (i < len)
                {
                    if (isEscape && sql[i] == '\\' && i + 1 < len)
                    {
                        i += 2;
                        continue;
                    }

                    if (sql[i] == '\'')
                    {
                        if (i + 1 < len && sql[i + 1] == '\'')
                        {
                            i += 2;
                            continue;
                        }

                        i++;
                        break;
                    }

                    i++;
                }

                tokens.Add(new SqlToken(SqlTokenKind.StringLiteral, start, i - start, sql[start..i]));
                continue;
            }

            // Double-quoted identifier
            if (c == '"')
            {
                int start = i;
                i++;
                while (i < len)
                {
                    if (sql[i] == '"')
                    {
                        if (i + 1 < len && sql[i + 1] == '"')
                        {
                            i += 2;
                            continue;
                        }

                        i++;
                        break;
                    }

                    i++;
                }

                tokens.Add(new SqlToken(SqlTokenKind.QuotedIdentifier, start, i - start, sql[start..i]));
                continue;
            }

            // Dollar-quoted string $$...$$ or $tag$...$tag$, or positional parameter $1
            if (c == '$')
            {
                string? tag = TryReadDollarTag(sql, i);
                if (tag is not null)
                {
                    int start = i;
                    i += tag.Length;
                    int end = sql.IndexOf(tag, i, StringComparison.Ordinal);
                    i = end >= 0 ? end + tag.Length : len;
                    tokens.Add(new SqlToken(SqlTokenKind.DollarQuotedString, start, i - start, sql[start..i]));
                    continue;
                }

                if (i + 1 < len && char.IsDigit(sql[i + 1]))
                {
                    int start = i;
                    i += 2;
                    while (i < len && char.IsDigit(sql[i]))
                    {
                        i++;
                    }

                    tokens.Add(new SqlToken(SqlTokenKind.Parameter, start, i - start, sql[start..i]));
                    continue;
                }
            }

            // Type cast ::
            if (c == ':' && i + 1 < len && sql[i + 1] == ':')
            {
                tokens.Add(new SqlToken(SqlTokenKind.TypeCast, i, 2, "::"));
                i += 2;
                continue;
            }

            // Punctuation
            switch (c)
            {
                case '.':
                    tokens.Add(new SqlToken(SqlTokenKind.Dot, i, 1, "."));
                    i++;
                    continue;
                case ',':
                    tokens.Add(new SqlToken(SqlTokenKind.Comma, i, 1, ","));
                    i++;
                    continue;
                case ';':
                    tokens.Add(new SqlToken(SqlTokenKind.Semicolon, i, 1, ";"));
                    i++;
                    continue;
                case '(':
                    tokens.Add(new SqlToken(SqlTokenKind.OpenParen, i, 1, "("));
                    i++;
                    continue;
                case ')':
                    tokens.Add(new SqlToken(SqlTokenKind.CloseParen, i, 1, ")"));
                    i++;
                    continue;
            }

            // Number
            if (char.IsDigit(c))
            {
                int start = i;
                while (i < len && (char.IsDigit(sql[i]) || (sql[i] == '.' && i + 1 < len && char.IsDigit(sql[i + 1]))))
                {
                    i++;
                }

                tokens.Add(new SqlToken(SqlTokenKind.Number, start, i - start, sql[start..i]));
                continue;
            }

            // Identifier or Keyword
            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                i++;
                while (i < len && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_' || sql[i] == '$'))
                {
                    i++;
                }

                string text = sql[start..i];
                SqlTokenKind kind = Keywords.Contains(text) ? SqlTokenKind.Keyword : SqlTokenKind.Identifier;
                tokens.Add(new SqlToken(kind, start, i - start, text));
                continue;
            }

            // Operators (including multi-char ->, ->>, #>, #>>, !=, <>, <=, >=, ||, @>, <?)
            if ("=<>!+-*/%&|^~@#?:".Contains(c, StringComparison.Ordinal))
            {
                int start = i;
                i++;
                while (i < len && "=<>!+-*/%&|^~@#?".Contains(sql[i], StringComparison.Ordinal))
                {
                    // Don't swallow start of comment -- or /*
                    if ((sql[i] == '-' && i + 1 < len && sql[i + 1] == '-') ||
                        (sql[i] == '/' && i + 1 < len && sql[i + 1] == '*'))
                    {
                        break;
                    }

                    i++;
                }

                tokens.Add(new SqlToken(SqlTokenKind.Operator, start, i - start, sql[start..i]));
                continue;
            }

            tokens.Add(new SqlToken(SqlTokenKind.Unknown, i, 1, sql[i..(i + 1)]));
            i++;
        }

        return tokens;
    }

    private static string? TryReadDollarTag(string sql, int pos)
    {
        int len = sql.Length;
        if (pos >= len || sql[pos] != '$')
        {
            return null;
        }

        int i = pos + 1;
        if (i < len && sql[i] == '$')
        {
            return "$$";
        }

        if (i >= len || !(char.IsLetter(sql[i]) || sql[i] == '_'))
        {
            return null;
        }

        i++;
        while (i < len && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
        {
            i++;
        }

        if (i < len && sql[i] == '$')
        {
            return sql[pos..(i + 1)];
        }

        return null;
    }
}
