using System.Globalization;
using System.Text;

namespace MyDb.Completion;

/// <summary>
/// Generates ergonomic DataGrip-style short table aliases (e.g. order_items -> oi, users -> u)
/// while avoiding SQL keywords and collisions with aliases already in scope.
/// </summary>
public static class AliasGenerator
{
    private static readonly HashSet<string> ReservedShortWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "as", "in", "is", "on", "or", "by", "to", "do", "no", "if", "at", "of", "go", "all", "and", "not", "set", "for", "end",
    };

    public static string Generate(string tableName, IReadOnlySet<string> usedAliases)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(usedAliases);

        string baseAlias = ComputeBaseAlias(tableName);

        if (ReservedShortWords.Contains(baseAlias) || SqlLexer.IsKeywordText(baseAlias))
        {
            baseAlias = tableName.Length >= 3
                ? tableName[..3].ToLowerInvariant()
                : baseAlias + "1";
            if (ReservedShortWords.Contains(baseAlias) || SqlLexer.IsKeywordText(baseAlias))
            {
                baseAlias += "_t";
            }
        }

        if (!usedAliases.Contains(baseAlias))
        {
            return baseAlias;
        }

        for (int n = 2; n < 100; n++)
        {
            string candidate = baseAlias + n.ToString(CultureInfo.InvariantCulture);
            if (!usedAliases.Contains(candidate))
            {
                return candidate;
            }
        }

        return baseAlias + "_x";
    }

    private static string ComputeBaseAlias(string tableName)
    {
        string cleaned = tableName.Trim('"');
        string[] snakeParts = cleaned.Split('_', StringSplitOptions.RemoveEmptyEntries);

        if (snakeParts.Length > 1)
        {
            StringBuilder sb = new(snakeParts.Length);
            foreach (string part in snakeParts)
            {
                if (part.Length > 0 && char.IsLetter(part[0]))
                {
                    sb.Append(char.ToLowerInvariant(part[0]));
                }
            }

            if (sb.Length > 0)
            {
                return sb.ToString();
            }
        }

        // Handle PascalCase / camelCase (e.g. OrderItems -> oi)
        StringBuilder camel = new();
        for (int i = 0; i < cleaned.Length; i++)
        {
            if (i == 0 || (char.IsUpper(cleaned[i]) && char.IsLower(cleaned[i - 1])))
            {
                if (char.IsLetter(cleaned[i]))
                {
                    camel.Append(char.ToLowerInvariant(cleaned[i]));
                }
            }
        }

        if (camel.Length > 1)
        {
            return camel.ToString();
        }

        // Single word: first letter (e.g. users -> u, orders -> o)
        foreach (char ch in cleaned)
        {
            if (char.IsLetter(ch))
            {
                return char.ToLowerInvariant(ch).ToString();
            }
        }

        return "t";
    }
}
