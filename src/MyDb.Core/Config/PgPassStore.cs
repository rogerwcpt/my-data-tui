using System.Globalization;
using System.Text;
using MyDb.Core.Models;

namespace MyDb.Core.Config;

/// <summary>
/// Manages standard PostgreSQL ~/.pgpass (or PGPASSFILE) entries so TUI users can
/// optionally remember passwords with 0600 owner-only permissions without ever storing
/// plaintext passwords in profiles.json.
/// </summary>
public static class PgPassStore
{
    public static string GetDefaultPath(Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;

        string? envPath = getEnv("PGPASSFILE");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            return ExpandHome(envPath.Trim());
        }

        if (OperatingSystem.IsWindows())
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "postgresql", "pgpass.conf");
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".pgpass");
    }

    public static string ResolvePassfilePath(ConnectionProfile profile, Func<string, string?>? getEnv = null)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (!string.IsNullOrWhiteSpace(profile.Passfile))
        {
            return ExpandHome(profile.Passfile.Trim());
        }

        return GetDefaultPath(getEnv);
    }

    public static bool HasEntry(
        ConnectionProfile profile,
        string? passfilePath = null,
        Func<string, string?>? getEnv = null)
    {
        ArgumentNullException.ThrowIfNull(profile);

        string path = string.IsNullOrWhiteSpace(passfilePath)
            ? ResolvePassfilePath(profile, getEnv)
            : ExpandHome(passfilePath.Trim());

        if (!File.Exists(path))
        {
            return false;
        }

        string portText = profile.Port.ToString(CultureInfo.InvariantCulture);
        try
        {
            foreach (string rawLine in File.ReadLines(path))
            {
                string trimmed = rawLine.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                {
                    continue;
                }

                string[]? fields = ParseLine(trimmed);
                if (fields is null)
                {
                    continue;
                }

                if (FieldMatches(fields[0], profile.Host, ignoreCase: true) &&
                    FieldMatches(fields[1], portText, ignoreCase: false) &&
                    FieldMatches(fields[2], profile.Database, ignoreCase: false) &&
                    FieldMatches(fields[3], profile.Username, ignoreCase: false))
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return false;
    }

    public static string Upsert(
        ConnectionProfile profile,
        string password,
        string? passfilePath = null,
        Func<string, string?>? getEnv = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrEmpty(password);

        string path = string.IsNullOrWhiteSpace(passfilePath)
            ? ResolvePassfilePath(profile, getEnv)
            : ExpandHome(passfilePath.Trim());

        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string portText = profile.Port.ToString(CultureInfo.InvariantCulture);
        string newLine = FormatLine(profile.Host, portText, profile.Database, profile.Username, password);

        List<string> lines = File.Exists(path)
            ? [.. File.ReadAllLines(path)]
            : [];

        bool replaced = false;
        for (int i = 0; i < lines.Count; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            string[]? fields = ParseLine(trimmed);
            if (fields is null)
            {
                continue;
            }

            // Replace exact matching entry only (preserve wildcard entries untouched).
            if (string.Equals(fields[0], profile.Host, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(fields[1], portText, StringComparison.Ordinal) &&
                string.Equals(fields[2], profile.Database, StringComparison.Ordinal) &&
                string.Equals(fields[3], profile.Username, StringComparison.Ordinal))
            {
                lines[i] = newLine;
                replaced = true;
                break;
            }
        }

        if (!replaced)
        {
            lines.Add(newLine);
        }

        string content = string.Join('\n', lines) + '\n';
        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return path;
    }

    public static string FormatLine(string host, string port, string database, string username, string password)
        => string.Join(':',
            EscapeField(host),
            EscapeField(port),
            EscapeField(database),
            EscapeField(username),
            EscapeField(password));

    public static string EscapeField(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        StringBuilder sb = new(value.Length);
        foreach (char c in value)
        {
            if (c is '\\' or ':')
            {
                sb.Append('\\');
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    public static string[]? ParseLine(string line)
    {
        List<string> parts = new(5);
        StringBuilder current = new();
        bool escaped = false;

        foreach (char c in line)
        {
            if (escaped)
            {
                current.Append(c);
                escaped = false;
                continue;
            }

            if (c == '\\')
            {
                escaped = true;
                continue;
            }

            if (c == ':' && parts.Count < 4)
            {
                parts.Add(current.ToString());
                current.Clear();
                continue;
            }

            current.Append(c);
        }

        if (escaped)
        {
            current.Append('\\');
        }

        parts.Add(current.ToString());
        return parts.Count == 5 ? [.. parts] : null;
    }

    private static bool FieldMatches(string pattern, string value, bool ignoreCase)
    {
        if (pattern == "*")
        {
            return true;
        }

        return string.Equals(
            pattern,
            value,
            ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static string ExpandHome(string path)
    {
        if (path.StartsWith("~/", StringComparison.Ordinal) || path == "~")
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return path == "~" ? home : Path.Combine(home, path[2..]);
        }

        return path;
    }
}
