using System.Text.Json;

namespace MyDb.Schema;

/// <summary>
/// Extracts unique dot-delimited JSON object key paths (e.g. "theme", "notifications", "notifications.email")
/// from sample JSON/JSONB documents for lock-free autocompletion.
/// </summary>
public static class JsonPathExtractor
{
    public static IReadOnlyList<string> ExtractPaths(
        IEnumerable<string?> jsonDocuments,
        int maxDepth = 4,
        int maxPaths = 128)
    {
        ArgumentNullException.ThrowIfNull(jsonDocuments);

        HashSet<string> paths = new(StringComparer.Ordinal);
        foreach (string? raw in jsonDocuments)
        {
            if (string.IsNullOrWhiteSpace(raw) || paths.Count >= maxPaths)
            {
                continue;
            }

            ReadOnlySpan<char> trimmed = raw.AsSpan().Trim();
            if (trimmed.Length < 2 || trimmed[0] != '{')
            {
                continue;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(raw);
                WalkElement(doc.RootElement, prefix: string.Empty, depth: 0, maxDepth, maxPaths, paths);
            }
            catch (JsonException)
            {
                // Ignore invalid or truncated JSON samples.
            }
        }

        List<string> ordered = [.. paths];
        ordered.Sort(StringComparer.OrdinalIgnoreCase);
        return ordered;
    }

    private static void WalkElement(
        JsonElement element,
        string prefix,
        int depth,
        int maxDepth,
        int maxPaths,
        HashSet<string> paths)
    {
        if (depth >= maxDepth || paths.Count >= maxPaths)
        {
            return;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in element.EnumerateObject())
            {
                if (paths.Count >= maxPaths)
                {
                    break;
                }

                string path = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}.{prop.Name}";
                paths.Add(path);

                if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    WalkElement(prop.Value, path, depth + 1, maxDepth, maxPaths, paths);
                }
                else if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    // Inspect first object element inside arrays for nested schema discovery.
                    foreach (JsonElement item in prop.Value.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object)
                        {
                            WalkElement(item, path, depth + 1, maxDepth, maxPaths, paths);
                            break;
                        }
                    }
                }
            }
        }
    }
}
