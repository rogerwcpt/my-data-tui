using MyDb.Core.Config;
using MyDb.Core.Models;
using Xunit;

namespace MyDb.Core.Tests;

public sealed class ProfileStoreTests
{
    [Fact]
    public void ParseAndValidate_ValidConfig_LoadsProfiles()
    {
        const string json = """
        {
          "defaultProfile": "local",
          "profiles": [
            {
              "name": "local",
              "host": "127.0.0.1",
              "port": 5432,
              "database": "app_dev",
              "username": "postgres",
              "readOnly": false,
              "badgeColor": "green"
            },
            {
              "name": "prod-ro",
              "host": "db.example.internal",
              "port": 5432,
              "database": "app_prod",
              "username": "readonly",
              "sslMode": "Require",
              "passwordEnv": "APP_PROD_DB_PASSWORD",
              "readOnly": true,
              "badgeColor": "red"
            }
          ]
        }
        """;

        ProfileLoadResult result = ProfileStore.ParseAndValidate(json);

        Assert.True(result.IsValid);
        Assert.Empty(result.Warnings);
        Assert.Equal("local", result.Config.DefaultProfile);
        Assert.Equal(2, result.Config.Profiles.Count);
        Assert.True(result.Config.Profiles[1].ReadOnly);
        Assert.Equal("Require", result.Config.Profiles[1].SslMode);
    }

    [Fact]
    public void ParseAndValidate_PlaintextPasswordField_EmitsWarningAndDoesNotPersist()
    {
        const string json = """
        {
          "profiles": [
            {
              "name": "insecure",
              "host": "localhost",
              "database": "testdb",
              "username": "postgres",
              "password": "super-secret-plaintext"
            }
          ]
        }
        """;

        ProfileLoadResult result = ProfileStore.ParseAndValidate(json);

        Assert.Empty(result.Errors);
        Assert.True(result.IsValid);
        Assert.Single(result.Warnings);
        Assert.Contains("plaintext 'password'", result.Warnings[0], StringComparison.OrdinalIgnoreCase);
        Assert.Single(result.Config.Profiles);
    }

    [Fact]
    public void ParseAndValidate_InvalidPortAndDuplicateName_ReportsErrors()
    {
        const string json = """
        {
          "profiles": [
            { "name": "dup", "host": "localhost", "port": 5432, "database": "a", "username": "u" },
            { "name": "dup", "host": "localhost", "port": 99999, "database": "b", "username": "u", "sslMode": "Bogus" }
          ]
        }
        """;

        ProfileLoadResult result = ProfileStore.ParseAndValidate(json);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("Duplicate profile name", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, e => e.Contains("invalid port", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, e => e.Contains("unknown sslMode", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ResolvePassword_RespectsPrecedence()
    {
        ConnectionProfile profile = new()
        {
            Name = "prod",
            Host = "db",
            Database = "app",
            Username = "u",
            PasswordEnv = "MY_CUSTOM_PASS",
        };

        string? envLookup(string key) => key switch
        {
            "MY_CUSTOM_PASS" => "from-custom-env",
            "PGPASSWORD" => "from-pgpassword",
            _ => null,
        };

        Assert.Equal("override", ProfileStore.ResolvePassword(profile, "override", envLookup));
        Assert.Equal("from-custom-env", ProfileStore.ResolvePassword(profile, null, envLookup));
        Assert.Equal("from-pgpassword", ProfileStore.ResolvePassword(profile with { PasswordEnv = null }, null, envLookup));
        Assert.Null(ProfileStore.ResolvePassword(profile with { PasswordEnv = null }, null, _ => null));
    }

    [Fact]
    public void SaveAndLoad_RoundTripsCleanly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"mydb-test-{Guid.NewGuid():N}");
        try
        {
            ProfileStore store = new(tempDir);
            ProfilesConfig config = new()
            {
                DefaultProfile = "dev",
                Profiles =
                [
                    new ConnectionProfile
                    {
                        Name = "dev",
                        Host = "127.0.0.1",
                        Port = 5432,
                        Database = "mydb",
                        Username = "postgres",
                        BadgeColor = "green",
                    },
                ],
            };

            store.Save(config);
            ProfileLoadResult loaded = store.Load();

            Assert.True(loaded.IsValid);
            Assert.Single(loaded.Config.Profiles);
            Assert.Equal("dev", loaded.Config.DefaultProfile);
            Assert.Equal("mydb", loaded.Config.Profiles[0].Database);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
