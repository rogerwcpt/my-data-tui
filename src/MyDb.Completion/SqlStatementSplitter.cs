namespace MyDb.Completion;

public sealed record SqlStatementSpan(int Start, int Length, string Text)
{
    public int End => Start + Length;
}

/// <summary>
/// Splits PostgreSQL scripts into individual statements respecting string literals, comments,
/// and dollar-quoted function bodies, and locates the statement at any cursor offset.
/// </summary>
public static class SqlStatementSplitter
{
    public static IReadOnlyList<SqlStatementSpan> Split(string sql)
    {
        if (string.IsNullOrEmpty(sql))
        {
            return [];
        }

        IReadOnlyList<SqlToken> tokens = SqlLexer.Tokenize(sql, includeTrivia: false);
        List<SqlStatementSpan> spans = [];

        int segStart = 0;
        int depth = 0;

        foreach (SqlToken token in tokens)
        {
            if (token.Kind == SqlTokenKind.OpenParen)
            {
                depth++;
            }
            else if (token.Kind == SqlTokenKind.CloseParen && depth > 0)
            {
                depth--;
            }
            else if (token.Kind == SqlTokenKind.Semicolon && depth == 0)
            {
                AddTrimmedSpan(sql, segStart, token.Start, spans);
                segStart = token.End;
            }
        }

        if (segStart < sql.Length)
        {
            AddTrimmedSpan(sql, segStart, sql.Length, spans);
        }

        return spans;
    }

    public static SqlStatementSpan? GetStatementAtCursor(string sql, int cursorOffset)
    {
        if (string.IsNullOrEmpty(sql))
        {
            return null;
        }

        int clamped = Math.Clamp(cursorOffset, 0, sql.Length);
        IReadOnlyList<SqlStatementSpan> statements = Split(sql);
        if (statements.Count == 0)
        {
            return null;
        }

        // Exact hit inside a statement (including immediately at its end).
        foreach (SqlStatementSpan span in statements)
        {
            if (clamped >= span.Start && clamped <= span.End)
            {
                return span;
            }
        }

        // If cursor is on whitespace or semicolon right after a statement on the same line, pick preceding statement.
        SqlStatementSpan? preceding = null;
        foreach (SqlStatementSpan span in statements)
        {
            if (span.End <= clamped)
            {
                preceding = span;
            }
            else
            {
                // Cursor sits between preceding and this span.
                if (preceding is not null)
                {
                    string betweenPrev = sql[preceding.End..clamped];
                    if (!betweenPrev.Contains(';', StringComparison.Ordinal))
                    {
                        return preceding;
                    }
                }

                return span;
            }
        }

        return preceding ?? statements[^1];
    }

    private static void AddTrimmedSpan(string sql, int rawStart, int rawEnd, List<SqlStatementSpan> spans)
    {
        int start = rawStart;
        int end = rawEnd;

        while (start < end && char.IsWhiteSpace(sql[start]))
        {
            start++;
        }

        while (end > start && char.IsWhiteSpace(sql[end - 1]))
        {
            end--;
        }

        if (end > start)
        {
            spans.Add(new SqlStatementSpan(start, end - start, sql[start..end]));
        }
    }
}
