using MyDb.Core.Config;
using MyDb.Core.Models;
using Npgsql;

namespace MyDb.Postgres;

public static class ConnectionStringFactory
{
    public static string Build(
        ConnectionProfile profile,
        string? passwordOverride = null,
        Func<string, string?>? getEnv = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        getEnv ??= Environment.GetEnvironmentVariable;

        NpgsqlConnectionStringBuilder builder = new()
        {
            Host = profile.Host,
            Port = profile.Port,
            Database = profile.Database,
            Username = profile.Username,
            ApplicationName = "mydb",
            Pooling = !profile.DisablePooling,
            NoResetOnClose = profile.NoResetOnClose,
        };

        if (!string.IsNullOrWhiteSpace(profile.SslMode) &&
            Enum.TryParse<SslMode>(profile.SslMode, ignoreCase: true, out SslMode sslMode))
        {
            builder.SslMode = sslMode;
        }

        string? password = ProfileStore.ResolvePassword(profile, passwordOverride, getEnv);
        if (!string.IsNullOrEmpty(password))
        {
            builder.Password = password;
        }

        string? passfile = !string.IsNullOrWhiteSpace(profile.Passfile)
            ? profile.Passfile
            : getEnv("PGPASSFILE");

        if (!string.IsNullOrWhiteSpace(passfile))
        {
            builder.Passfile = passfile;
        }

        return builder.ConnectionString;
    }
}
