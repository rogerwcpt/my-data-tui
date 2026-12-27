using MyDb.Core.Models;

namespace MyDb.Core.Providers;

/// <summary>
/// Dialect-agnostic manual transaction state tracker scanning top-level BEGIN/START/COMMIT/END/ROLLBACK verbs.
/// </summary>
public static class TransactionStateTracker
{
    public static SessionTransactionState ComputeNext(
        SessionTransactionState current,
        string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return current;
        }

        SessionTransactionState state = current == SessionTransactionState.Disconnected
            ? SessionTransactionState.Idle
            : current;

        string[] statements = sql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string stmt in statements)
        {
            string normalized = StripLeadingCommentsAndWhitespace(stmt);
            if (string.IsNullOrEmpty(normalized))
            {
                continue;
            }

            if (StartsWithWord(normalized, "BEGIN") || StartsWithWord(normalized, "START"))
            {
                state = SessionTransactionState.InTransaction;
            }
            else if (StartsWithWord(normalized, "COMMIT") || StartsWithWord(normalized, "END"))
            {
                state = SessionTransactionState.Idle;
            }
            else if (StartsWithWord(normalized, "ROLLBACK"))
            {
                // ROLLBACK TO [SAVEPOINT] keeps the outer transaction open.
                string rest = normalized["ROLLBACK".Length..].TrimStart();
                if (!StartsWithWord(rest, "TO"))
                {
                    state = SessionTransactionState.Idle;
                }
            }
        }

        return state;
    }

    private static string StripLeadingCommentsAndWhitespace(string sql)
    {
        int i = 0;
        int len = sql.Length;
        while (i < len)
        {
            if (char.IsWhiteSpace(sql[i]))
            {
                i++;
                continue;
            }

            if (sql[i] == '-' && i + 1 < len && sql[i + 1] == '-')
            {
                i += 2;
                while (i < len && sql[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            if (sql[i] == '/' && i + 1 < len && sql[i + 1] == '*')
            {
                i += 2;
                int depth = 1;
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

                continue;
            }

            break;
        }

        return i < len ? sql[i..] : string.Empty;
    }

    private static bool StartsWithWord(string text, string keyword)
    {
        if (!text.StartsWith(keyword, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return text.Length == keyword.Length || !char.IsLetterOrDigit(text[keyword.Length]);
    }
}
