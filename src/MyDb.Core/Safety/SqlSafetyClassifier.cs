namespace MyDb.Core.Safety;

public enum SqlRiskLevel
{
    ReadOnly,
    Write,
    Destructive,
}

public sealed record SqlSafetyAssessment(
    SqlRiskLevel RiskLevel,
    string? Reason = null)
{
    public bool IsReadOnly => RiskLevel == SqlRiskLevel.ReadOnly;
    public bool IsWrite => RiskLevel != SqlRiskLevel.ReadOnly;
    public bool IsDestructive => RiskLevel == SqlRiskLevel.Destructive;
}

/// <summary>
/// Classifies SQL statements for read-only and destructive-query guardrails,
/// properly ignoring string literals, quoted identifiers, comments, and PostgreSQL dollar-quoted blocks.
/// </summary>
public static class SqlSafetyClassifier
{
    private static readonly HashSet<string> ReadOnlyLeadingKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "SHOW", "VALUES", "TABLE", "DESCRIBE",
    };

    private static readonly HashSet<string> WriteKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "INSERT", "UPDATE", "DELETE", "MERGE", "CREATE", "ALTER", "DROP",
        "TRUNCATE", "GRANT", "REVOKE", "COPY", "CALL", "DO", "VACUUM",
        "REINDEX", "CLUSTER", "REFRESH", "COMMENT", "SECURITY", "LOCK",
    };

    public static SqlSafetyAssessment Classify(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return new SqlSafetyAssessment(SqlRiskLevel.ReadOnly);
        }

        List<SimpleToken> tokens = TokenizeSignificant(sql);
        if (tokens.Count == 0)
        {
            return new SqlSafetyAssessment(SqlRiskLevel.ReadOnly);
        }

        // Split into individual statements on top-level semicolons and take the highest risk.
        SqlSafetyAssessment highest = new(SqlRiskLevel.ReadOnly);
        int start = 0;
        for (int i = 0; i <= tokens.Count; i++)
        {
            if (i == tokens.Count || (tokens[i].Depth == 0 && tokens[i].Text == ";"))
            {
                if (i > start)
                {
                    SqlSafetyAssessment current = ClassifySingleStatement(tokens.GetRange(start, i - start));
                    if (current.RiskLevel > highest.RiskLevel)
                    {
                        highest = current;
                    }
                }

                start = i + 1;
            }
        }

        return highest;
    }

    private static SqlSafetyAssessment ClassifySingleStatement(List<SimpleToken> tokens)
    {
        if (tokens.Count == 0)
        {
            return new SqlSafetyAssessment(SqlRiskLevel.ReadOnly);
        }

        string first = tokens[0].Text;

        // Handle EXPLAIN [ANALYZE] ...
        if (first.Equals("EXPLAIN", StringComparison.OrdinalIgnoreCase))
        {
            bool hasAnalyze = false;
            int idx = 1;
            while (idx < tokens.Count)
            {
                string t = tokens[idx].Text;
                if (t == "(")
                {
                    int depth = tokens[idx].Depth;
                    idx++;
                    while (idx < tokens.Count && tokens[idx].Depth >= depth)
                    {
                        if (tokens[idx].Text.Equals("ANALYZE", StringComparison.OrdinalIgnoreCase) ||
                            tokens[idx].Text.Equals("ANALYSE", StringComparison.OrdinalIgnoreCase))
                        {
                            hasAnalyze = true;
                        }

                        idx++;
                    }

                    continue;
                }

                if (t.Equals("ANALYZE", StringComparison.OrdinalIgnoreCase) ||
                    t.Equals("ANALYSE", StringComparison.OrdinalIgnoreCase))
                {
                    hasAnalyze = true;
                    idx++;
                    continue;
                }

                if (t.Equals("VERBOSE", StringComparison.OrdinalIgnoreCase) ||
                    t.Equals("COSTS", StringComparison.OrdinalIgnoreCase) ||
                    t.Equals("BUFFERS", StringComparison.OrdinalIgnoreCase) ||
                    t.Equals("TIMING", StringComparison.OrdinalIgnoreCase))
                {
                    idx++;
                    continue;
                }

                break;
            }

            if (hasAnalyze && idx < tokens.Count)
            {
                SqlSafetyAssessment inner = ClassifySingleStatement(tokens.GetRange(idx, tokens.Count - idx));
                if (inner.IsWrite)
                {
                    return inner with { Reason = $"EXPLAIN ANALYZE executes inner write statement ({inner.Reason ?? "write"})." };
                }
            }

            return new SqlSafetyAssessment(SqlRiskLevel.ReadOnly);
        }

        // Handle WITH [RECURSIVE] cte AS (...) <main statement>
        if (first.Equals("WITH", StringComparison.OrdinalIgnoreCase))
        {
            // Check both CTE bodies and main top-level statement for writes/destructive operations.
            SqlSafetyAssessment cteRisk = new(SqlRiskLevel.ReadOnly);

            // Find top-level DML verb after CTE definitions (depth 0).
            for (int i = 1; i < tokens.Count; i++)
            {
                SimpleToken tok = tokens[i];
                if (tok.Depth == 0)
                {
                    if (tok.Text.Equals("UPDATE", StringComparison.OrdinalIgnoreCase) ||
                        tok.Text.Equals("DELETE", StringComparison.OrdinalIgnoreCase) ||
                        tok.Text.Equals("INSERT", StringComparison.OrdinalIgnoreCase) ||
                        tok.Text.Equals("MERGE", StringComparison.OrdinalIgnoreCase) ||
                        tok.Text.Equals("SELECT", StringComparison.OrdinalIgnoreCase))
                    {
                        SqlSafetyAssessment mainRisk = ClassifySingleStatement(tokens.GetRange(i, tokens.Count - i));
                        return mainRisk.RiskLevel >= cteRisk.RiskLevel ? mainRisk : cteRisk;
                    }
                }
                else if (WriteKeywords.Contains(tok.Text))
                {
                    SqlSafetyAssessment innerWrite = new(SqlRiskLevel.Write, $"Data-modifying CTE contains '{tok.Text.ToUpperInvariant()}'.");
                    if (innerWrite.RiskLevel > cteRisk.RiskLevel)
                    {
                        cteRisk = innerWrite;
                    }
                }
            }

            return cteRisk;
        }

        if (first.Equals("TRUNCATE", StringComparison.OrdinalIgnoreCase))
        {
            return new SqlSafetyAssessment(SqlRiskLevel.Destructive, "TRUNCATE permanently removes all rows from the target table.");
        }

        if (first.Equals("DROP", StringComparison.OrdinalIgnoreCase))
        {
            return new SqlSafetyAssessment(SqlRiskLevel.Destructive, "DROP permanently removes database objects.");
        }

        if (first.Equals("UPDATE", StringComparison.OrdinalIgnoreCase))
        {
            bool hasWhere = tokens.Any(t => t.Depth == 0 && t.Text.Equals("WHERE", StringComparison.OrdinalIgnoreCase));
            return hasWhere
                ? new SqlSafetyAssessment(SqlRiskLevel.Write, "UPDATE modifies existing rows.")
                : new SqlSafetyAssessment(SqlRiskLevel.Destructive, "UPDATE without a WHERE clause will modify every row in the table.");
        }

        if (first.Equals("DELETE", StringComparison.OrdinalIgnoreCase))
        {
            bool hasWhere = tokens.Any(t => t.Depth == 0 && t.Text.Equals("WHERE", StringComparison.OrdinalIgnoreCase));
            return hasWhere
                ? new SqlSafetyAssessment(SqlRiskLevel.Write, "DELETE removes matching rows.")
                : new SqlSafetyAssessment(SqlRiskLevel.Destructive, "DELETE without a WHERE clause will delete every row in the table.");
        }

        if (ReadOnlyLeadingKeywords.Contains(first))
        {
            return new SqlSafetyAssessment(SqlRiskLevel.ReadOnly);
        }

        // Session/transaction control statements are allowed in read-only mode unless they mutate data.
        if (first.Equals("SET", StringComparison.OrdinalIgnoreCase) ||
            first.Equals("BEGIN", StringComparison.OrdinalIgnoreCase) ||
            first.Equals("START", StringComparison.OrdinalIgnoreCase) ||
            first.Equals("COMMIT", StringComparison.OrdinalIgnoreCase) ||
            first.Equals("ROLLBACK", StringComparison.OrdinalIgnoreCase) ||
            first.Equals("END", StringComparison.OrdinalIgnoreCase) ||
            first.Equals("RESET", StringComparison.OrdinalIgnoreCase))
        {
            return new SqlSafetyAssessment(SqlRiskLevel.ReadOnly);
        }

        if (WriteKeywords.Contains(first))
        {
            return new SqlSafetyAssessment(SqlRiskLevel.Write, $"Statement begins with write keyword '{first.ToUpperInvariant()}'.");
        }

        return new SqlSafetyAssessment(SqlRiskLevel.Write, $"Unrecognized statement verb '{first}' treated as potential write.");
    }

    private readonly record struct SimpleToken(string Text, int Depth);

    private static List<SimpleToken> TokenizeSignificant(string sql)
    {
        List<SimpleToken> result = [];
        int i = 0;
        int len = sql.Length;
        int depth = 0;

        while (i < len)
        {
            char c = sql[i];

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            // Line comment --
            if (c == '-' && i + 1 < len && sql[i + 1] == '-')
            {
                i += 2;
                while (i < len && sql[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            // Nested block comment /* ... */
            if (c == '/' && i + 1 < len && sql[i + 1] == '*')
            {
                int commentDepth = 1;
                i += 2;
                while (i < len && commentDepth > 0)
                {
                    if (sql[i] == '/' && i + 1 < len && sql[i + 1] == '*')
                    {
                        commentDepth++;
                        i += 2;
                    }
                    else if (sql[i] == '*' && i + 1 < len && sql[i + 1] == '/')
                    {
                        commentDepth--;
                        i += 2;
                    }
                    else
                    {
                        i++;
                    }
                }

                continue;
            }

            // Single-quoted string (including E'...')
            if (c == '\'' || ((c == 'E' || c == 'e') && i + 1 < len && sql[i + 1] == '\''))
            {
                bool escape = c is 'E' or 'e';
                i += escape ? 2 : 1;
                while (i < len)
                {
                    if (escape && sql[i] == '\\' && i + 1 < len)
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

                result.Add(new SimpleToken(sql[start..i], depth));
                continue;
            }

            // Dollar-quoted string $$...$$ or $tag$...$tag$
            if (c == '$')
            {
                string? tag = TryReadDollarTag(sql, i);
                if (tag is not null)
                {
                    i += tag.Length;
                    int end = sql.IndexOf(tag, i, StringComparison.Ordinal);
                    i = end >= 0 ? end + tag.Length : len;
                    continue;
                }
            }

            if (c == '(')
            {
                depth++;
                result.Add(new SimpleToken("(", depth));
                i++;
                continue;
            }

            if (c == ')')
            {
                result.Add(new SimpleToken(")", depth));
                if (depth > 0)
                {
                    depth--;
                }

                i++;
                continue;
            }

            if (c == ';')
            {
                result.Add(new SimpleToken(";", depth));
                i++;
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                i++;
                while (i < len && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_' || sql[i] == '$'))
                {
                    i++;
                }

                result.Add(new SimpleToken(sql[start..i], depth));
                continue;
            }

            i++;
        }

        return result;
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
