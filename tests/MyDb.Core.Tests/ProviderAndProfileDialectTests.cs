using MyDb.Core.Config;
using MyDb.Core.Models;
using MyDb.Core.Providers;
using MyDb.Schema;
using Xunit;

namespace MyDb.Core.Tests;

public sealed class ProviderAndProfileDialectTests
{
    [Fact]
    public void ProfileStore_ValidatesSqliteProfileWithoutHostOrUsername()
    {
        const string json = """
            {
              "defaultProfile": "local-sqlite",
              "profiles": [
                {
                  "name": "local-sqlite",
                  "dialect": "Sqlite",
                  "database": "/tmp/app.db",
                  "readOnly": true
                },
                {
                  "name": "local-pg",
                  "host": "127.0.0.1",
                  "port": 5432,
                  "database": "dev",
                  "username": "postgres"
                }
              ]
            }
            """;

        ProfileLoadResult result = ProfileStore.ParseAndValidate(json);
        Assert.True(result.IsValid);
        Assert.Empty(result.Errors);
        Assert.Equal(2, result.Config.Profiles.Count);
        Assert.Equal(DatabaseDialect.Sqlite, result.Config.Profiles[0].Dialect);
        Assert.Equal(DatabaseDialect.Postgres, result.Config.Profiles[1].Dialect);
    }

    [Fact]
    public void ProfileStore_RejectsSqliteProfileWithoutDatabasePath()
    {
        const string json = """
            {
              "profiles": [
                {
                  "name": "bad-sqlite",
                  "dialect": "Sqlite",
                  "database": ""
                }
              ]
            }
            """;

        ProfileLoadResult result = ProfileStore.ParseAndValidate(json);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("database", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DatabaseProviderRegistry_ThrowsNotSupportedForUnregisteredDialect()
    {
        await using DatabaseProviderRegistry registry = new([]);
        Assert.False(registry.TryGetProvider(DatabaseDialect.Sqlite, out _));
        Assert.Throws<NotSupportedException>(() => registry.GetProvider(DatabaseDialect.Postgres));
    }

    [Fact]
    public void JsonPathExtractor_ExtractsNestedKeysAndIgnoresMalformedJson()
    {
        IReadOnlyList<string> paths = JsonPathExtractor.ExtractPaths(
        [
            "{\"theme\":\"dark\",\"notifications\":{\"email\":true,\"channels\":[{\"type\":\"slack\",\"enabled\":true}]}}",
            "{not valid json",
            null,
            "{\"billing\":{\"plan\":\"enterprise\"}}",
        ]);

        Assert.Contains("theme", paths);
        Assert.Contains("notifications", paths);
        Assert.Contains("notifications.email", paths);
        Assert.Contains("notifications.channels", paths);
        Assert.Contains("notifications.channels.type", paths);
        Assert.Contains("billing.plan", paths);
    }
}
