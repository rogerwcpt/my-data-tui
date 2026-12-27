namespace MyDb.Core.Config;

public sealed record SavedQueryFile(
    string Name,
    string RelativePath,
    string FullPath,
    DateTimeOffset LastModified);

/// <summary>
/// Folder-backed SQL query library stored under ~/.config/mydb/queries/*.sql.
/// </summary>
public sealed class SavedQueryStore
{
    private readonly string _queriesDir;

    public SavedQueryStore(string? configDirectory = null)
    {
        _queriesDir = Path.GetFullPath(ConfigPaths.GetQueriesDirectory(configDirectory));
    }

    public string QueriesDirectory => _queriesDir;

    public IReadOnlyList<SavedQueryFile> List(string? search = null)
    {
        if (!Directory.Exists(_queriesDir))
        {
            return [];
        }

        List<SavedQueryFile> results = [];
        foreach (string file in Directory.EnumerateFiles(_queriesDir, "*.sql", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(_queriesDir, file).Replace('\\', '/');
            string name = Path.ChangeExtension(relative, null);

            if (!string.IsNullOrWhiteSpace(search) &&
                !relative.Contains(search, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FileInfo fi = new(file);
            results.Add(new SavedQueryFile(name, relative, file, fi.LastWriteTimeUtc));
        }

        results.Sort(static (a, b) => string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase));
        return results;
    }

    public string Read(SavedQueryFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        EnsureInsideQueriesDirectory(file.FullPath);
        return File.ReadAllText(file.FullPath);
    }

    public SavedQueryFile Save(string name, string sql)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Query name cannot be empty.", nameof(name));
        }

        string normalized = name.Trim().Replace('\\', '/').TrimStart('/');
        if (!normalized.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
        {
            normalized += ".sql";
        }

        string fullPath = Path.GetFullPath(Path.Combine(_queriesDir, normalized));
        EnsureInsideQueriesDirectory(fullPath);

        string? parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        File.WriteAllText(fullPath, sql ?? string.Empty);
        string relative = Path.GetRelativePath(_queriesDir, fullPath).Replace('\\', '/');
        return new SavedQueryFile(Path.ChangeExtension(relative, null), relative, fullPath, DateTimeOffset.UtcNow);
    }

    public void Delete(SavedQueryFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        EnsureInsideQueriesDirectory(file.FullPath);
        if (File.Exists(file.FullPath))
        {
            File.Delete(file.FullPath);
        }
    }

    private void EnsureInsideQueriesDirectory(string fullPath)
    {
        string resolved = Path.GetFullPath(fullPath);
        string rootWithSep = _queriesDir.EndsWith(Path.DirectorySeparatorChar)
            ? _queriesDir
            : _queriesDir + Path.DirectorySeparatorChar;

        if (!resolved.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Saved query path must remain inside the queries directory.");
        }
    }
}
