using MyDb.Core.Config;
using MyDb.Core.Models;
using Xunit;

namespace MyDb.Core.Tests;

public sealed class PgPassStoreTests
{
    [Fact]
    public void Upsert_CreatesFileWithEscapedFieldsAndOwnerOnlyPermissions()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"mydb-pgpass-{Guid.NewGuid():N}");
        string passfile = Path.Combine(tempDir, ".pgpass");

        try
        {
            ConnectionProfile profile = new()
            {
                Name = "dev",
                Host = "127.0.0.1",
                Port = 5432,
                Database = "app_dev",
                Username = "postgres",
            };

            string writtenPath = PgPassStore.Upsert(profile, @"p@ss:w\rd!", passfile);

            Assert.Equal(passfile, writtenPath);
            Assert.True(File.Exists(passfile));
            Assert.True(PgPassStore.HasEntry(profile, passfile));

            string[] lines = File.ReadAllLines(passfile);
            Assert.Single(lines);
            Assert.Equal(@"127.0.0.1:5432:app_dev:postgres:p@ss\:w\\rd!", lines[0]);

            string[]? parsed = PgPassStore.ParseLine(lines[0]);
            Assert.NotNull(parsed);
            Assert.Equal(@"p@ss:w\rd!", parsed![4]);

            if (!OperatingSystem.IsWindows())
            {
                UnixFileMode mode = File.GetUnixFileMode(passfile);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
            }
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
    public void Upsert_UpdatesExistingEntryAndPreservesCommentsAndOtherLines()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"mydb-pgpass-{Guid.NewGuid():N}");
        string passfile = Path.Combine(tempDir, ".pgpass");

        try
        {
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(passfile, "# existing comment\nlocalhost:5432:other:alice:old1\n127.0.0.1:5432:postgres:postgres:old2\n");

            ConnectionProfile profile = new()
            {
                Name = "dev",
                Host = "127.0.0.1",
                Port = 5432,
                Database = "postgres",
                Username = "postgres",
            };

            PgPassStore.Upsert(profile, "new-secret", passfile);

            string[] lines = File.ReadAllLines(passfile);
            Assert.Equal(3, lines.Length);
            Assert.Equal("# existing comment", lines[0]);
            Assert.Equal("localhost:5432:other:alice:old1", lines[1]);
            Assert.Equal("127.0.0.1:5432:postgres:postgres:new-secret", lines[2]);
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
    public void HasEntry_MatchesWildcards()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"mydb-pgpass-{Guid.NewGuid():N}");
        string passfile = Path.Combine(tempDir, ".pgpass");

        try
        {
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(passfile, "127.0.0.1:5432:*:postgres:secret\n");

            ConnectionProfile profile = new()
            {
                Name = "dev",
                Host = "127.0.0.1",
                Port = 5432,
                Database = "any_db",
                Username = "postgres",
            };

            Assert.True(PgPassStore.HasEntry(profile, passfile));
            Assert.False(PgPassStore.HasEntry(profile with { Username = "other" }, passfile));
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
