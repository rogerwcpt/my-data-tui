using Microsoft.Data.Sqlite;
using MyDb.Core.Models;

namespace MyDb.Sqlite;

public static class SqliteConnectionStringFactory
{
    public static string Build(ConnectionProfile profile, bool readOnlyOverride = false)
    {
        ArgumentNullException.ThrowIfNull(profile);

        string dataSource = ExpandPath(profile.Database);
        bool isMemory = dataSource.Equals(":memory:", StringComparison.OrdinalIgnoreCase);

        SqliteConnectionStringBuilder builder = new()
        {
            DataSource = dataSource,
            ForeignKeys = true,
            Pooling = !profile.DisablePooling && !isMemory,
        };

        if (isMemory)
        {
            builder.Mode = SqliteOpenMode.Memory;
        }
        else if (profile.ReadOnly || readOnlyOverride)
        {
            builder.Mode = SqliteOpenMode.ReadOnly;
        }
        else
        {
            builder.Mode = SqliteOpenMode.ReadWriteCreate;
        }

        return builder.ConnectionString;
    }

    private static string ExpandPath(string rawPath)
    {
        string trimmed = rawPath.Trim();
        if (trimmed.StartsWith("~/", StringComparison.Ordinal) ||
            trimmed.StartsWith("~\\", StringComparison.Ordinal))
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, trimmed[2..]);
        }

        return trimmed;
    }
}
