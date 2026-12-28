using System.IO.Compression;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using MyDb.Cli;
using MyDb.Core.Config;
using MyDb.Core.Export;
using MyDb.Core.Models;
using MyDb.Sqlite;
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
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                try
                {
                    Directory.Delete(tempDir, recursive: true);
                }
                catch (IOException)
                {
                }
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
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                try
                {
                    Directory.Delete(tempDir, recursive: true);
                }
                catch (IOException)
                {
                }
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
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                try
                {
                    Directory.Delete(tempDir, recursive: true);
                }
                catch (IOException)
                {
                }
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
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                try
                {
                    Directory.Delete(tempDir, recursive: true);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    [Fact]
    public async Task SqliteEndToEnd_DefaultFetchCapsAt500_AndExportExportsAllRowsToCsvAndXlsx()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"mydb-e2e-export-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "test.db");

        try
        {
            ConnectionProfile sqliteProfile = new()
            {
                Name = "sqlite-e2e",
                Dialect = DatabaseDialect.Sqlite,
                Database = dbPath,
            };

            // Seed 1,250 rows in SQLite
            await using (SqliteTabSession seedSession = new(sqliteProfile))
            {
                await seedSession.ExecuteAsync(
                    "CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT, price REAL);",
                    new QueryExecutionOptions(MaxRows: 1));

                await seedSession.ExecuteAsync(
                    """
                    WITH RECURSIVE cnt(x) AS (
                        SELECT 1
                        UNION ALL
                        SELECT x + 1 FROM cnt WHERE x < 1250
                    )
                    INSERT INTO items (id, name, price)
                    SELECT x, 'item-' || x, x * 1.5 FROM cnt;
                    """,
                    new QueryExecutionOptions(MaxRows: 1));
            }

            // 1. Default interactive fetch caps at 500 rows (DataGrip behavior)
            await using SqliteTabSession tabSession = new(sqliteProfile);
            string selectSql = "SELECT id, name, price FROM items ORDER BY id";
            QueryResult firstPage = await tabSession.ExecuteAsync(selectSql, new QueryExecutionOptions());

            Assert.Equal(500, firstPage.Rows.Count);
            Assert.True(firstPage.WasTruncated);
            Assert.True(tabSession.HasMoreRows);

            // 2. Full export to CSV exports all 1,250 rows (draining parked reader)
            string tabCsvPath = Path.Combine(tempDir, "tab-full.csv");
            FullExportOutcome tabCsv = await FullResultExporter.ExportFromTabSessionAsync(
                tabSession,
                firstPage,
                selectSql,
                OutputFormat.Csv,
                tabCsvPath,
                exportFullResultSet: true);

            Assert.True(tabCsv.ExportedFullResultSet);
            Assert.Equal(1250, tabCsv.RowsExported);
            string[] tabCsvLines = File.ReadAllLines(tabCsvPath);
            Assert.Equal(1251, tabCsvLines.Length);
            Assert.Equal("id,name,price", tabCsvLines[0]);
            Assert.Equal("1250,item-1250,1875", tabCsvLines[1250]);

            // 3. Second full export to XLSX re-streams the query and exports all 1,250 rows
            string tabXlsxPath = Path.Combine(tempDir, "tab-full.xlsx");
            FullExportOutcome tabXlsx = await FullResultExporter.ExportFromTabSessionAsync(
                tabSession,
                firstPage,
                selectSql,
                OutputFormat.Xlsx,
                tabXlsxPath,
                exportFullResultSet: true);

            Assert.True(tabXlsx.ExportedFullResultSet);
            Assert.Equal(1250, tabXlsx.RowsExported);

            using (ZipArchive zip = ZipFile.OpenRead(tabXlsxPath))
            {
                XDocument sheetDoc = XDocument.Load(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
                XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                Assert.Equal(1251, sheetDoc.Descendants(ns + "row").Count());
            }

            // 4. CLI --out exports all 1,250 rows to CSV and XLSX (auto-inferring format by extension)
            ProfileStore store = new(tempDir);
            store.Save(new ProfilesConfig
            {
                DefaultProfile = "sqlite-e2e",
                Profiles = [sqliteProfile],
            });

            string cliCsvPath = Path.Combine(tempDir, "cli-full.csv");
            int csvExit = await Program.BuildRootCommand()
                .Parse(["--config-dir", tempDir, "query", "-p", "sqlite-e2e", selectSql, "--out", cliCsvPath])
                .InvokeAsync();
            Assert.Equal(Program.ExitOk, csvExit);
            Assert.Equal(1251, File.ReadAllLines(cliCsvPath).Length);

            string cliXlsxPath = Path.Combine(tempDir, "cli-full.xlsx");
            int xlsxExit = await Program.BuildRootCommand()
                .Parse(["--config-dir", tempDir, "query", "-p", "sqlite-e2e", selectSql, "--out", cliXlsxPath])
                .InvokeAsync();
            Assert.Equal(Program.ExitOk, xlsxExit);

            using (ZipArchive zip = ZipFile.OpenRead(cliXlsxPath))
            {
                XDocument sheetDoc = XDocument.Load(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
                XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                Assert.Equal(1251, sheetDoc.Descendants(ns + "row").Count());
            }

            // 5. CLI --format xlsx without --out fails cleanly with ExitUsage
            int missingOutExit = await Program.BuildRootCommand()
                .Parse(["--config-dir", tempDir, "query", "-p", "sqlite-e2e", selectSql, "--format", "xlsx"])
                .InvokeAsync();
            Assert.Equal(Program.ExitUsage, missingOutExit);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                try
                {
                    Directory.Delete(tempDir, recursive: true);
                }
                catch (IOException)
                {
                }
            }
        }
    }
}
