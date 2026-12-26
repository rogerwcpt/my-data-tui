using System.Text.Json;
using MyDb.Core.Config;
using MyDb.Core.Models;
using MyDb.Core.Serialization;

namespace MyDb.Core.History;

public sealed class HistoryStore
{
    private readonly string _historyPath;

    public HistoryStore(string? configDirectory = null)
    {
        _historyPath = ConfigPaths.GetHistoryPath(configDirectory);
    }

    public string HistoryPath => _historyPath;

    public void Append(QueryHistoryEntry entry)
    {
        string? dir = Path.GetDirectoryName(_historyPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string line = JsonSerializer.Serialize(entry, MyDbCompactJsonContext.Default.QueryHistoryEntry);
        File.AppendAllText(_historyPath, line + Environment.NewLine);
    }

    public IReadOnlyList<QueryHistoryEntry> ReadRecent(
        int limit = 100,
        string? profile = null,
        string? search = null)
    {
        if (!File.Exists(_historyPath))
        {
            return [];
        }

        List<QueryHistoryEntry> all = [];
        foreach (string rawLine in File.ReadLines(_historyPath))
        {
            if (string.IsNullOrWhiteSpace(rawLine))
            {
                continue;
            }

            try
            {
                QueryHistoryEntry? entry = JsonSerializer.Deserialize(rawLine, MyDbCompactJsonContext.Default.QueryHistoryEntry);
                if (entry is null)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(profile) &&
                    !entry.Profile.Equals(profile, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(search) &&
                    !entry.Sql.Contains(search, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                all.Add(entry);
            }
            catch (JsonException)
            {
                // Skip corrupted lines without breaking history access.
            }
        }

        all.Reverse();
        return limit > 0 && all.Count > limit ? all.GetRange(0, limit) : all;
    }
}
