using MyDb.Cli;
using MyDb.Core.Config;
using MyDb.Core.Models;
using Xunit;

namespace MyDb.Postgres.Tests;

public sealed class CliBehaviorTests
{
    [Fact]
    public async Task Query_WriteWithoutAllowWrite_ExitsWithCode3()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"mydb-cli-{Guid.NewGuid():N}");
        try
        {
            ProfileStore store = new(tempDir);
            store.Save(new ProfilesConfig
            {
                DefaultProfile = "local",
                Profiles =
                [
                    new ConnectionProfile
                    {
                        Name = "local",
                        Host = "127.0.0.1",
                        Port = 5432,
                        Database = "dev",
                        Username = "postgres",
                        ReadOnly = false,
                    },
                ],
            });

            int exitCode = await Program.BuildRootCommand()
                .Parse(["--config-dir", tempDir, "query", "-p", "local", "DELETE FROM users WHERE id = 1"])
                .InvokeAsync();

            Assert.Equal(Program.ExitWriteBlocked, exitCode);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Query_WriteOnReadOnlyProfileEvenWithAllowWrite_ExitsWithCode3()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"mydb-cli-{Guid.NewGuid():N}");
        try
        {
            ProfileStore store = new(tempDir);
            store.Save(new ProfilesConfig
            {
                DefaultProfile = "prod-ro",
                Profiles =
                [
                    new ConnectionProfile
                    {
                        Name = "prod-ro",
                        Host = "127.0.0.1",
                        Port = 5432,
                        Database = "prod",
                        Username = "ro",
                        ReadOnly = true,
                    },
                ],
            });

            int exitCode = await Program.BuildRootCommand()
                .Parse(["--config-dir", tempDir, "query", "-p", "prod-ro", "--allow-write", "UPDATE users SET active = false WHERE id = 1"])
                .InvokeAsync();

            Assert.Equal(Program.ExitWriteBlocked, exitCode);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ProfilesValidate_ValidConfig_ReturnsExitOk()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"mydb-cli-{Guid.NewGuid():N}");
        try
        {
            ProfileStore store = new(tempDir);
            store.Save(new ProfilesConfig
            {
                DefaultProfile = "local",
                Profiles =
                [
                    new ConnectionProfile
                    {
                        Name = "local",
                        Host = "127.0.0.1",
                        Database = "dev",
                        Username = "postgres",
                    },
                ],
            });

            int exitCode = await Program.BuildRootCommand()
                .Parse(["--config-dir", tempDir, "profiles", "validate"])
                .InvokeAsync();

            Assert.Equal(Program.ExitOk, exitCode);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ExplainAnalyze_WriteWithoutAllowWrite_ExitsWithCode3()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"mydb-cli-exp-{Guid.NewGuid():N}");
        try
        {
            ProfileStore store = new(tempDir);
            store.Save(new ProfilesConfig
            {
                DefaultProfile = "local",
                Profiles =
                [
                    new ConnectionProfile
                    {
                        Name = "local",
                        Host = "127.0.0.1",
                        Database = "dev",
                        Username = "postgres",
                    },
                ],
            });

            int exitCode = await Program.BuildRootCommand()
                .Parse(["--config-dir", tempDir, "explain", "-p", "local", "--analyze", "DELETE FROM users WHERE id = 1"])
                .InvokeAsync();

            Assert.Equal(Program.ExitWriteBlocked, exitCode);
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
