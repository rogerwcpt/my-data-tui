namespace MyDb.Completion;

/// <summary>
/// Fast fuzzy matcher supporting prefix, word-boundary initials (oi -> order_items),
/// substring, and ordered subsequence matching (em -> email).
/// </summary>
public static class FuzzyMatcher
{
    public static int? Score(string candidate, string query)
    {
        if (string.IsNullOrEmpty(query))
        {
            return 500;
        }

        if (string.IsNullOrEmpty(candidate))
        {
            return null;
        }

        if (candidate.Equals(query, StringComparison.OrdinalIgnoreCase))
        {
            return 1000;
        }

        if (candidate.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            int brevityBonus = Math.Max(0, 50 - (candidate.Length - query.Length));
            return 800 + brevityBonus;
        }

        // Check snake_case / camelCase word-boundary initials match (e.g., "oi" -> "order_items")
        if (MatchesInitials(candidate, query))
        {
            return 700 + Math.Max(0, 30 - candidate.Length);
        }

        int subIdx = candidate.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (subIdx >= 0)
        {
            bool atBoundary = subIdx == 0 || candidate[subIdx - 1] is '_' or '.' or ' ';
            return (atBoundary ? 620 : 520) - Math.Min(subIdx * 2, 60);
        }

        // Ordered subsequence match (e.g., "em" -> "email", "uid" -> "user_id")
        int qi = 0;
        int score = 300;
        int prevMatch = -2;

        for (int ci = 0; ci < candidate.Length && qi < query.Length; ci++)
        {
            if (char.ToLowerInvariant(candidate[ci]) == char.ToLowerInvariant(query[qi]))
            {
                if (ci == prevMatch + 1)
                {
                    score += 20;
                }

                if (ci == 0 || candidate[ci - 1] is '_' or '.' or ' ' ||
                    (char.IsUpper(candidate[ci]) && char.IsLower(candidate[ci - 1])))
                {
                    score += 25;
                }

                prevMatch = ci;
                qi++;
            }
        }

        if (qi == query.Length)
        {
            return score - Math.Min(candidate.Length, 40);
        }

        return null;
    }

    private static bool MatchesInitials(string candidate, string query)
    {
        int qi = 0;
        for (int i = 0; i < candidate.Length && qi < query.Length; i++)
        {
            bool isBoundary = i == 0 ||
                              candidate[i - 1] is '_' or '.' or ' ' ||
                              (char.IsUpper(candidate[i]) && char.IsLower(candidate[i - 1]));

            if (isBoundary && char.ToLowerInvariant(candidate[i]) == char.ToLowerInvariant(query[qi]))
            {
                qi++;
            }
        }

        return qi == query.Length;
    }
}
