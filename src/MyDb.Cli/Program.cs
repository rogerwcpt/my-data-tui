using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using MyDb.Completion;
using MyDb.Completion.Lsp;
using MyDb.Core.Config;
using MyDb.Core.Export;
using MyDb.Core.History;
using MyDb.Core.Models;
using MyDb.Core.Providers;
using MyDb.Core.Safety;
using MyDb.Core.Serialization;
using MyDb.Postgres;
using MyDb.Schema;
using MyDb.Sqlite;

namespace MyDb.Cli;

public static class Program
{
    public const int ExitOk = 0;
    public const int ExitError = 1;
    public const int ExitUsage = 2;
    public const int ExitWriteBlocked = 3;

    public static DatabaseProviderRegistry CreateProviderRegistry()
        => new([new PostgresDatabaseProvider(), new SqliteDatabaseProvider()]);

    public static async Task<int> Main(string[] args)
    {
        RootCommand root = BuildRootCommand();
        return await root.Parse(args).InvokeAsync().ConfigureAwait(false);
    }

    public static RootCommand BuildRootCommand()
    {
        Option<string?> configDirOption = new("--config-dir")
        {
            Description = "Override config directory (defaults to ~/.config/mydb or MYDB_CONFIG_DIR).",
            Recursive = true,
        };

        RootCommand root = new("mydb-cli — Headless multi-dialect SQL CLI (PostgreSQL & SQLite) sharing profiles with mydb TUI");
        root.Options.Add(configDirOption);

        root.Subcommands.Add(BuildProfilesCommand(configDirOption));
        root.Subcommands.Add(BuildQueryCommand(configDirOption));
        root.Subcommands.Add(BuildExplainCommand(configDirOption));
        root.Subcommands.Add(BuildSchemaCommand(configDirOption));
        root.Subcommands.Add(BuildCompleteCommand(configDirOption));
        root.Subcommands.Add(BuildLintCommand(configDirOption));
        root.Subcommands.Add(BuildHistoryCommand(configDirOption));

        return root;
    }

    private static Command BuildProfilesCommand(Option<string?> configDirOption)
    {
        Command profilesCmd = new("profiles", "List or validate connection profiles");

        Option<string> formatOpt = new("--format", "-f")
        {
            Description = "Output format: table or json.",
            DefaultValueFactory = _ => "table",
        };

        Command listCmd = new("list", "List configured connection profiles");
        listCmd.Options.Add(formatOpt);
        listCmd.SetAction(parseResult =>
        {
            string? configDir = parseResult.GetValue(configDirOption);
            string format = parseResult.GetValue(formatOpt) ?? "table";
            ProfileStore store = new(configDir);
            ProfileLoadResult loaded = store.Load();
            EmitWarnings(loaded.Warnings);

            if (!loaded.IsValid)
            {
                foreach (string err in loaded.Errors)
                {
                    Console.Error.WriteLine($"Error: {err}");
                }

                return ExitUsage;
            }

            if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
            {
                Console.Out.WriteLine(JsonSerializer.Serialize(loaded.Config, MyDbJsonContext.Default.ProfilesConfig));
                return ExitOk;
            }

            QueryResult table = new()
            {
                Columns =
                [
                    new ColumnMetadata("name", "text"),
                    new ColumnMetadata("default", "text"),
                    new ColumnMetadata("dialect", "text"),
                    new ColumnMetadata("host", "text"),
                    new ColumnMetadata("port", "int4", IsNumeric: true),
                    new ColumnMetadata("database", "text"),
                    new ColumnMetadata("username", "text"),
                    new ColumnMetadata("readOnly", "bool"),
                    new ColumnMetadata("sslMode", "text"),
                ],
                Rows = loaded.Config.Profiles.Select(p => new string?[]
                {
                    p.Name,
                    p.Name.Equals(loaded.Config.DefaultProfile, StringComparison.OrdinalIgnoreCase) ? "*" : "",
                    p.Dialect.ToString(),
                    p.Dialect == DatabaseDialect.Sqlite ? "-" : p.Host,
                    p.Dialect == DatabaseDialect.Sqlite ? "-" : p.Port.ToString(CultureInfo.InvariantCulture),
                    p.Database,
                    p.Dialect == DatabaseDialect.Sqlite ? "-" : p.Username,
                    p.ReadOnly ? "true" : "false",
                    p.Dialect == DatabaseDialect.Sqlite ? "-" : (p.SslMode ?? "Prefer"),
                }).ToList(),
            };

            ResultExporter.Write(table, OutputFormat.Table, Console.Out);
            return ExitOk;
        });

        Command validateCmd = new("validate", "Validate profiles.json and report any warnings or errors");
        validateCmd.SetAction(parseResult =>
        {
            string? configDir = parseResult.GetValue(configDirOption);
            ProfileStore store = new(configDir);
            if (!File.Exists(store.ProfilesPath))
            {
                Console.Error.WriteLine($"No profiles file found at {store.ProfilesPath}");
                return ExitUsage;
            }

            ProfileLoadResult loaded = store.Load();
            EmitWarnings(loaded.Warnings);

            if (!loaded.IsValid)
            {
                foreach (string err in loaded.Errors)
                {
                    Console.Error.WriteLine($"Error: {err}");
                }

                return ExitUsage;
            }

            Console.Out.WriteLine($"OK: {loaded.Config.Profiles.Count} profile(s) valid ({store.ProfilesPath}).");
            return ExitOk;
        });

        profilesCmd.Subcommands.Add(listCmd);
        profilesCmd.Subcommands.Add(validateCmd);
        return profilesCmd;
    }

    private static Command BuildQueryCommand(Option<string?> configDirOption)
    {
        Argument<string?> sqlArg = new("sql")
        {
            Description = "SQL query to execute (reads from stdin if omitted).",
            Arity = ArgumentArity.ZeroOrOne,
        };

        Option<string?> profileOpt = new("--profile", "-p")
        {
            Description = "Connection profile name (defaults to defaultProfile).",
        };

        Option<string> formatOpt = new("--format", "-f")
        {
            Description = "Output format: table, json, jsonl, csv, markdown, xlsx.",
            DefaultValueFactory = _ => "table",
        };

        Option<string?> outOpt = new("--out", "-o")
        {
            Description = "Export full result set to file (supports csv, xlsx, json, jsonl, markdown, table).",
        };

        Option<int?> maxRowsOpt = new("--max-rows")
        {
            Description = "Maximum number of rows to fetch (0 = unlimited; default 500 for stdout, unlimited with --out).",
        };

        Option<bool> allOpt = new("--all")
        {
            Description = "Fetch all rows without applying the default 500-row cap.",
        };

        Option<int?> timeoutOpt = new("--timeout")
        {
            Description = "Command timeout in seconds.",
        };

        Option<bool> allowWriteOpt = new("--allow-write")
        {
            Description = "Allow write or DDL statements on non-read-only profiles.",
        };

        Command queryCmd = new("query", "Execute SQL against a configured database profile");
        queryCmd.Arguments.Add(sqlArg);
        queryCmd.Options.Add(profileOpt);
        queryCmd.Options.Add(formatOpt);
        queryCmd.Options.Add(outOpt);
        queryCmd.Options.Add(maxRowsOpt);
        queryCmd.Options.Add(allOpt);
        queryCmd.Options.Add(timeoutOpt);
        queryCmd.Options.Add(allowWriteOpt);

        queryCmd.SetAction(async (parseResult, ct) =>
        {
            string? configDir = parseResult.GetValue(configDirOption);
            string? sql = parseResult.GetValue(sqlArg);
            if (string.IsNullOrWhiteSpace(sql))
            {
                if (!Console.IsInputRedirected)
                {
                    Console.Error.WriteLine("Error: Provide SQL as an argument or pipe it via stdin.");
                    return ExitUsage;
                }

                sql = await Console.In.ReadToEndAsync(ct).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(sql))
            {
                Console.Error.WriteLine("Error: Empty SQL input.");
                return ExitUsage;
            }

            string? outPath = parseResult.GetValue(outOpt);
            string formatStr = parseResult.GetValue(formatOpt) ?? "table";
            bool formatWasImplicit = parseResult.GetResult(formatOpt)?.Implicit ?? true;
            OutputFormat format;

            if (formatWasImplicit && !string.IsNullOrWhiteSpace(outPath) && TryInferFormatFromPath(outPath, out OutputFormat inferred))
            {
                format = inferred;
            }
            else if (!Enum.TryParse<OutputFormat>(formatStr, ignoreCase: true, out format))
            {
                Console.Error.WriteLine($"Error: Unknown format '{formatStr}'. Use table, json, jsonl, csv, markdown, or xlsx.");
                return ExitUsage;
            }

            if (format == OutputFormat.Xlsx && string.IsNullOrWhiteSpace(outPath))
            {
                Console.Error.WriteLine("Error: XLSX is a binary format and requires --out <path.xlsx>.");
                return ExitUsage;
            }

            ProfileStore profileStore = new(configDir);
            ProfileLoadResult loaded = profileStore.Load();
            EmitWarnings(loaded.Warnings);
            if (!loaded.IsValid)
            {
                foreach (string err in loaded.Errors)
                {
                    Console.Error.WriteLine($"Error: {err}");
                }

                return ExitUsage;
            }

            string? requestedProfile = parseResult.GetValue(profileOpt);
            ConnectionProfile? profile = ProfileStore.ResolveProfile(loaded.Config, requestedProfile);
            if (profile is null)
            {
                Console.Error.WriteLine(string.IsNullOrWhiteSpace(requestedProfile)
                    ? $"Error: No profile specified and no defaultProfile configured in {profileStore.ProfilesPath}."
                    : $"Error: Profile '{requestedProfile}' not found in {profileStore.ProfilesPath}.");
                return ExitUsage;
            }

            bool allowWrite = parseResult.GetValue(allowWriteOpt);
            SqlSafetyAssessment safety = SqlSafetyClassifier.Classify(sql);

            if (safety.IsWrite)
            {
                if (profile.ReadOnly)
                {
                    Console.Error.WriteLine($"Blocked (exit 3): Profile '{profile.Name}' is read-only. {safety.Reason}");
                    return ExitWriteBlocked;
                }

                if (!allowWrite)
                {
                    Console.Error.WriteLine($"Blocked (exit 3): Write statement requires --allow-write. {safety.Reason}");
                    return ExitWriteBlocked;
                }
            }

            SettingsStore settingsStore = new(configDir);
            AppSettings settings = settingsStore.Load();
            int? explicitMaxRows = parseResult.GetValue(maxRowsOpt);
            bool fetchAll = parseResult.GetValue(allOpt);
            bool isFileExport = !string.IsNullOrWhiteSpace(outPath);

            // Exporting to a file (--out) or passing --all streams the entire database result set
            // unless the user explicitly constrains --max-rows.
            int maxRows = explicitMaxRows ?? (fetchAll || isFileExport ? 0 : settings.DefaultMaxRows);
            int timeout = parseResult.GetValue(timeoutOpt) ?? (isFileExport ? 0 : settings.CommandTimeoutSeconds);

            HistoryStore historyStore = new(configDir);
            await using DatabaseProviderRegistry providers = CreateProviderRegistry();

            try
            {
                QueryExecutionOptions options = new(
                    MaxRows: maxRows,
                    CommandTimeoutSeconds: timeout,
                    ReadOnly: profile.ReadOnly || !allowWrite);

                if (isFileExport)
                {
                    ResultStreamWriter? streamWriter = null;
                    try
                    {
                        StreamedQuerySummary summary = await providers.ExecuteStreamingAsync(
                            profile,
                            sql,
                            options,
                            onColumns: cols => streamWriter = ResultStreamWriter.CreateFile(outPath!, format, cols),
                            onRow: row => streamWriter?.WriteRow(row),
                            cancellationToken: ct).ConfigureAwait(false);

                        streamWriter ??= ResultStreamWriter.CreateFile(outPath!, format, summary.Columns);
                        streamWriter.Complete();
                        streamWriter.Dispose();
                        streamWriter = null;

                        historyStore.Append(new QueryHistoryEntry
                        {
                            Timestamp = DateTimeOffset.UtcNow,
                            Profile = profile.Name,
                            Database = profile.Database,
                            Sql = sql.Trim(),
                            ElapsedMs = summary.ElapsedMs,
                            Rows = (int)Math.Min(summary.RowCount, int.MaxValue),
                            Ok = true,
                        });

                        string limitNote = maxRows > 0 && summary.RowCount >= maxRows ? $" (capped at {maxRows} rows)" : string.Empty;
                        Console.Error.WriteLine($"{summary.RowCount} row(s) exported as {format} to {outPath} in {summary.ElapsedMs} ms{limitNote}");
                        return ExitOk;
                    }
                    catch
                    {
                        streamWriter?.Dispose();
                        TryDeleteFile(outPath!);
                        throw;
                    }
                }

                QueryResult result = await providers.ExecuteAsync(profile, sql, options, cancellationToken: ct).ConfigureAwait(false);

                historyStore.Append(new QueryHistoryEntry
                {
                    Timestamp = DateTimeOffset.UtcNow,
                    Profile = profile.Name,
                    Database = profile.Database,
                    Sql = sql.Trim(),
                    ElapsedMs = result.ElapsedMs,
                    Rows = result.Rows.Count,
                    Ok = true,
                });

                ResultExporter.Write(result, format, Console.Out);

                string truncNote = result.WasTruncated ? $" (truncated at {maxRows} rows; use --all or --out to fetch all)" : string.Empty;
                Console.Error.WriteLine($"{result.Rows.Count} row(s) in {result.ElapsedMs} ms{truncNote}");
                return ExitOk;
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("Query canceled.");
                return ExitError;
            }
            catch (Exception ex)
            {
                historyStore.Append(new QueryHistoryEntry
                {
                    Timestamp = DateTimeOffset.UtcNow,
                    Profile = profile.Name,
                    Database = profile.Database,
                    Sql = sql.Trim(),
                    ElapsedMs = 0,
                    Rows = 0,
                    Ok = false,
                    Error = ex.Message,
                });

                Console.Error.WriteLine($"Error: {ex.Message}");
                return ExitError;
            }
        });

        return queryCmd;
    }

    private static Command BuildExplainCommand(Option<string?> configDirOption)
    {
        Argument<string?> sqlArg = new("sql")
        {
            Description = "SQL statement to explain (reads from stdin if omitted).",
            Arity = ArgumentArity.ZeroOrOne,
        };

        Option<string?> profileOpt = new("--profile", "-p") { Description = "Connection profile name." };
        Option<bool> analyzeOpt = new("--analyze", "-a") { Description = "Run EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) on PostgreSQL to capture live timings." };
        Option<bool> allowWriteOpt = new("--allow-write") { Description = "Allow EXPLAIN ANALYZE on write statements on non-read-only profiles." };
        Option<string> formatOpt = new("--format", "-f")
        {
            Description = "Output format: tree or json.",
            DefaultValueFactory = _ => "tree",
        };
        Option<int?> timeoutOpt = new("--timeout") { Description = "Command timeout in seconds." };

        Command explainCmd = new("explain", "Run EXPLAIN (PostgreSQL JSON / SQLite QUERY PLAN) and render a plan tree");
        explainCmd.Arguments.Add(sqlArg);
        explainCmd.Options.Add(profileOpt);
        explainCmd.Options.Add(analyzeOpt);
        explainCmd.Options.Add(allowWriteOpt);
        explainCmd.Options.Add(formatOpt);
        explainCmd.Options.Add(timeoutOpt);

        explainCmd.SetAction(async (parseResult, ct) =>
        {
            string? configDir = parseResult.GetValue(configDirOption);
            string? sql = parseResult.GetValue(sqlArg);
            if (string.IsNullOrWhiteSpace(sql))
            {
                if (!Console.IsInputRedirected)
                {
                    Console.Error.WriteLine("Error: Provide SQL as an argument or pipe it via stdin.");
                    return ExitUsage;
                }

                sql = await Console.In.ReadToEndAsync(ct).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(sql))
            {
                Console.Error.WriteLine("Error: Empty SQL input.");
                return ExitUsage;
            }

            ProfileStore store = new(configDir);
            ProfileLoadResult loaded = store.Load();
            EmitWarnings(loaded.Warnings);
            if (!loaded.IsValid)
            {
                foreach (string err in loaded.Errors)
                {
                    Console.Error.WriteLine($"Error: {err}");
                }

                return ExitUsage;
            }

            string? requestedProfile = parseResult.GetValue(profileOpt);
            ConnectionProfile? profile = ProfileStore.ResolveProfile(loaded.Config, requestedProfile);
            if (profile is null)
            {
                Console.Error.WriteLine($"Error: Profile '{requestedProfile ?? "(default)"}' not found.");
                return ExitUsage;
            }

            bool analyze = parseResult.GetValue(analyzeOpt);
            bool allowWrite = parseResult.GetValue(allowWriteOpt);
            if (analyze)
            {
                SqlSafetyAssessment safety = SqlSafetyClassifier.Classify(sql);
                if (safety.IsWrite)
                {
                    if (profile.ReadOnly)
                    {
                        Console.Error.WriteLine($"Blocked (exit 3): EXPLAIN ANALYZE on a write statement is not allowed on read-only profile '{profile.Name}'.");
                        return ExitWriteBlocked;
                    }

                    if (!allowWrite)
                    {
                        Console.Error.WriteLine("Blocked (exit 3): EXPLAIN ANALYZE on a write statement requires --allow-write.");
                        return ExitWriteBlocked;
                    }
                }
            }

            SettingsStore settingsStore = new(configDir);
            AppSettings settings = settingsStore.Load();
            int timeout = parseResult.GetValue(timeoutOpt) ?? settings.CommandTimeoutSeconds;
            string format = parseResult.GetValue(formatOpt) ?? "tree";

            await using DatabaseProviderRegistry providers = CreateProviderRegistry();
            try
            {
                MyDb.Core.Explain.ExplainPlanResult plan = await providers.ExplainAsync(
                    profile,
                    sql,
                    analyze: analyze,
                    commandTimeoutSeconds: timeout,
                    cancellationToken: ct).ConfigureAwait(false);

                if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
                {
                    Console.Out.WriteLine(plan.RawJson);
                }
                else
                {
                    Console.Out.Write(MyDb.Core.Explain.ExplainPlanParser.FormatAsTextTree(plan));
                }

                return ExitOk;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                return ExitError;
            }
        });

        return explainCmd;
    }

    private static Command BuildSchemaCommand(Option<string?> configDirOption)
    {
        Option<string?> profileOpt = new("--profile", "-p") { Description = "Connection profile name." };
        Option<string?> schemaOpt = new("--schema", "-s") { Description = "Filter to a specific schema." };
        Option<string?> tableOpt = new("--table", "-t") { Description = "Inspect a specific table (schema.table or table)." };
        Option<string> formatOpt = new("--format", "-f")
        {
            Description = "Output format: table or json.",
            DefaultValueFactory = _ => "table",
        };

        Command schemaCmd = new("schema", "Inspect database schema metadata (tables, views, columns, FKs, indexes)");
        schemaCmd.Options.Add(profileOpt);
        schemaCmd.Options.Add(schemaOpt);
        schemaCmd.Options.Add(tableOpt);
        schemaCmd.Options.Add(formatOpt);

        schemaCmd.SetAction(async (parseResult, ct) =>
        {
            string? configDir = parseResult.GetValue(configDirOption);
            string? requestedProfile = parseResult.GetValue(profileOpt);
            string? filterSchema = parseResult.GetValue(schemaOpt);
            string? filterTable = parseResult.GetValue(tableOpt);
            string format = parseResult.GetValue(formatOpt) ?? "table";

            ProfileStore store = new(configDir);
            ProfileLoadResult loaded = store.Load();
            EmitWarnings(loaded.Warnings);
            if (!loaded.IsValid)
            {
                foreach (string err in loaded.Errors)
                {
                    Console.Error.WriteLine($"Error: {err}");
                }

                return ExitUsage;
            }

            ConnectionProfile? profile = ProfileStore.ResolveProfile(loaded.Config, requestedProfile);
            if (profile is null)
            {
                Console.Error.WriteLine($"Error: Profile '{requestedProfile ?? "(default)"}' not found.");
                return ExitUsage;
            }

            await using DatabaseProviderRegistry providers = CreateProviderRegistry();

            try
            {
                SchemaSnapshot snapshot = await providers.IntrospectAsync(profile, cancellationToken: ct).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(filterTable))
                {
                    TableInfo? table = snapshot.FindTableByQualifiedOrUnqualified(filterTable);
                    if (table is null)
                    {
                        Console.Error.WriteLine($"Error: Table '{filterTable}' not found.");
                        return ExitError;
                    }

                    if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.Out.WriteLine(JsonSerializer.Serialize(table, SchemaJsonContext.Default.TableInfo));
                        return ExitOk;
                    }

                    QueryResult colTable = new()
                    {
                        Columns =
                        [
                            new ColumnMetadata("column", "text"),
                            new ColumnMetadata("type", "text"),
                            new ColumnMetadata("nullable", "bool"),
                            new ColumnMetadata("key", "text"),
                            new ColumnMetadata("default", "text"),
                        ],
                        Rows = table.Columns.Select(c => new string?[]
                        {
                            c.Name,
                            c.DataType,
                            c.IsNullable ? "YES" : "NO",
                            (c.IsPrimaryKey, snapshot.IsForeignKeyColumn(table, c.Name)) switch
                            {
                                (true, true) => "PK,FK",
                                (true, false) => "PK",
                                (false, true) => "FK",
                                _ => "",
                            },
                            c.DefaultExpression,
                        }).ToList(),
                    };

                    ResultExporter.Write(colTable, OutputFormat.Table, Console.Out);
                    return ExitOk;
                }

                if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(filterSchema))
                    {
                        IReadOnlyList<TableInfo> filtered = snapshot.GetTablesInSchema(filterSchema);
                        Console.Out.WriteLine(JsonSerializer.Serialize(filtered, SchemaJsonContext.Default.IReadOnlyListTableInfo));
                    }
                    else
                    {
                        Console.Out.WriteLine(JsonSerializer.Serialize(snapshot, SchemaJsonContext.Default.SchemaSnapshot));
                    }

                    return ExitOk;
                }

                IEnumerable<TableInfo> tables = string.IsNullOrWhiteSpace(filterSchema)
                    ? snapshot.Tables
                    : snapshot.GetTablesInSchema(filterSchema);

                QueryResult summary = new()
                {
                    Columns =
                    [
                        new ColumnMetadata("schema", "text"),
                        new ColumnMetadata("name", "text"),
                        new ColumnMetadata("kind", "text"),
                        new ColumnMetadata("columns", "int4", IsNumeric: true),
                        new ColumnMetadata("fks", "int4", IsNumeric: true),
                    ],
                    Rows = tables.Select(t => new string?[]
                    {
                        t.Schema,
                        t.Name,
                        t.Kind.ToString(),
                        t.Columns.Count.ToString(CultureInfo.InvariantCulture),
                        snapshot.GetOutboundForeignKeys(t).Count.ToString(CultureInfo.InvariantCulture),
                    }).ToList(),
                };

                ResultExporter.Write(summary, OutputFormat.Table, Console.Out);
                return ExitOk;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                return ExitError;
            }
        });

        return schemaCmd;
    }

    private static Command BuildCompleteCommand(Option<string?> configDirOption)
    {
        Option<string?> profileOpt = new("--profile", "-p") { Description = "Connection profile name for live schema introspection." };
        Option<string?> schemaFileOpt = new("--schema-file") { Description = "Optional offline SchemaSnapshot JSON file (skips DB connection)." };
        Option<string> sqlOpt = new("--sql")
        {
            Description = "SQL text to complete.",
            Required = true,
        };
        Option<int?> cursorOpt = new("--cursor", "-c") { Description = "0-based cursor character offset (defaults to end of SQL)." };
        Option<int> limitOpt = new("--limit", "-n")
        {
            Description = "Maximum completion suggestions.",
            DefaultValueFactory = _ => 15,
        };
        Option<string> formatOpt = new("--format", "-f")
        {
            Description = "Output format: table or json.",
            DefaultValueFactory = _ => "table",
        };
        Option<bool> signatureOpt = new("--signature")
        {
            Description = "Output function signature help at cursor instead of completion items.",
        };

        Command completeCmd = new("complete", "Run the FK/subquery/JSONB-aware SQL completion engine headlessly at a cursor offset");
        completeCmd.Options.Add(profileOpt);
        completeCmd.Options.Add(schemaFileOpt);
        completeCmd.Options.Add(sqlOpt);
        completeCmd.Options.Add(cursorOpt);
        completeCmd.Options.Add(limitOpt);
        completeCmd.Options.Add(formatOpt);
        completeCmd.Options.Add(signatureOpt);

        completeCmd.SetAction(async (parseResult, ct) =>
        {
            string? configDir = parseResult.GetValue(configDirOption);
            string? requestedProfile = parseResult.GetValue(profileOpt);
            string? schemaFile = parseResult.GetValue(schemaFileOpt);
            string sql = parseResult.GetValue(sqlOpt) ?? string.Empty;
            int cursor = parseResult.GetValue(cursorOpt) ?? sql.Length;
            int limit = parseResult.GetValue(limitOpt);
            string format = parseResult.GetValue(formatOpt) ?? "table";
            bool signatureMode = parseResult.GetValue(signatureOpt);

            SchemaSnapshot snapshot;
            string? dialect = null;
            if (!string.IsNullOrWhiteSpace(schemaFile))
            {
                if (!File.Exists(schemaFile))
                {
                    Console.Error.WriteLine($"Error: Schema file '{schemaFile}' not found.");
                    return ExitUsage;
                }

                string json = await File.ReadAllTextAsync(schemaFile, ct).ConfigureAwait(false);
                snapshot = JsonSerializer.Deserialize(json, SchemaJsonContext.Default.SchemaSnapshot) ?? SchemaSnapshot.Empty;
            }
            else
            {
                ProfileStore store = new(configDir);
                ProfileLoadResult loaded = store.Load();
                EmitWarnings(loaded.Warnings);
                if (!loaded.IsValid)
                {
                    foreach (string err in loaded.Errors)
                    {
                        Console.Error.WriteLine($"Error: {err}");
                    }

                    return ExitUsage;
                }

                ConnectionProfile? profile = ProfileStore.ResolveProfile(loaded.Config, requestedProfile);
                if (profile is null)
                {
                    Console.Error.WriteLine($"Error: Profile '{requestedProfile ?? "(default)"}' not found. Pass -p or --schema-file.");
                    return ExitUsage;
                }

                dialect = profile.Dialect.ToString().ToLowerInvariant();
                await using DatabaseProviderRegistry providers = CreateProviderRegistry();
                snapshot = await providers.IntrospectAsync(profile, cancellationToken: ct).ConfigureAwait(false);
            }

            if (signatureMode)
            {
                FunctionSignatureHelp? sig = SqlCompletionEngine.GetSignatureHelp(
                    sql, cursor, snapshot, new CompletionOptions { Dialect = dialect });
                if (sig is null)
                {
                    Console.Error.WriteLine("No active function signature at cursor.");
                    return ExitOk;
                }

                if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
                {
                    Console.Out.WriteLine(JsonSerializer.Serialize(sig, CompletionJsonContext.Default.FunctionSignatureHelp));
                }
                else
                {
                    Console.Out.WriteLine(sig.FormatActiveSignature());
                }

                return ExitOk;
            }

            HistoryStore historyStore = new(configDir);
            IReadOnlyList<QueryHistoryEntry> recent = historyStore.ReadRecent(200, profile: requestedProfile);
            IReadOnlyDictionary<(string TableA, string TableB), int> joinPairs =
                SqlScopeAnalyzer.ExtractJoinedTablePairs(recent.Select(static r => r.Sql));

            IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(
                sql,
                cursor,
                snapshot,
                new CompletionOptions { MaxItems = limit, RecentJoinPairs = joinPairs, Dialect = dialect });

            if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
            {
                Console.Out.WriteLine(JsonSerializer.Serialize(items, CompletionJsonContext.Default.IReadOnlyListCompletionItem));
                return ExitOk;
            }

            QueryResult table = new()
            {
                Columns =
                [
                    new ColumnMetadata("kind", "text"),
                    new ColumnMetadata("label", "text"),
                    new ColumnMetadata("detail", "text"),
                    new ColumnMetadata("score", "int4", IsNumeric: true),
                ],
                Rows = items.Select(i => new string?[]
                {
                    i.Kind.ToString(),
                    i.Label,
                    i.Detail,
                    i.Score.ToString(CultureInfo.InvariantCulture),
                }).ToList(),
            };

            ResultExporter.Write(table, OutputFormat.Table, Console.Out);
            return ExitOk;
        });

        return completeCmd;
    }

    private static Command BuildLintCommand(Option<string?> configDirOption)
    {
        Argument<string?> sqlArg = new("sql")
        {
            Description = "SQL query to lint via postgres-language-server (reads from stdin if omitted).",
            Arity = ArgumentArity.ZeroOrOne,
        };

        Option<string?> lspCmdOpt = new("--lsp-cmd")
        {
            Description = "Explicit path/command for postgres-language-server (overrides settings.json and PATH).",
        };

        Option<string> formatOpt = new("--format", "-f")
        {
            Description = "Output format: table or json.",
            DefaultValueFactory = _ => "table",
        };

        Command lintCmd = new("lint", "Lint PostgreSQL SQL using the optional postgres-language-server JSON-RPC bridge");
        lintCmd.Arguments.Add(sqlArg);
        lintCmd.Options.Add(lspCmdOpt);
        lintCmd.Options.Add(formatOpt);

        lintCmd.SetAction(async (parseResult, ct) =>
        {
            string? configDir = parseResult.GetValue(configDirOption);
            string? sql = parseResult.GetValue(sqlArg);
            if (string.IsNullOrWhiteSpace(sql))
            {
                if (!Console.IsInputRedirected)
                {
                    Console.Error.WriteLine("Error: Provide SQL as an argument or pipe it via stdin.");
                    return ExitUsage;
                }

                sql = await Console.In.ReadToEndAsync(ct).ConfigureAwait(false);
            }

            SettingsStore settingsStore = new(configDir);
            AppSettings settings = settingsStore.Load();
            string? cmd = parseResult.GetValue(lspCmdOpt) ?? settings.LanguageServerCommand;
            string format = parseResult.GetValue(formatOpt) ?? "table";

            await using PostgresLanguageServerClient? client = await PostgresLanguageServerClient
                .TryStartAsync(cmd, cancellationToken: ct)
                .ConfigureAwait(false);

            if (client is null)
            {
                Console.Error.WriteLine("Error: postgres-language-server not found. Install it or pass --lsp-cmd / set MYDB_PGLS_PATH.");
                return ExitError;
            }

            IReadOnlyList<SqlDiagnostic> diags = await client
                .RequestDiagnosticsAsync("inmemory://mydb/lint.sql", sql ?? string.Empty, TimeSpan.FromSeconds(5), ct)
                .ConfigureAwait(false);

            if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
            {
                Console.Out.WriteLine(JsonSerializer.Serialize(diags, SqlDiagnosticJsonContext.Default.IReadOnlyListSqlDiagnostic));
                return diags.Any(static d => d.Severity == SqlDiagnosticSeverity.Error) ? ExitError : ExitOk;
            }

            if (diags.Count == 0)
            {
                Console.Out.WriteLine("OK: 0 diagnostics.");
                return ExitOk;
            }

            QueryResult table = new()
            {
                Columns =
                [
                    new ColumnMetadata("severity", "text"),
                    new ColumnMetadata("line", "int4", IsNumeric: true),
                    new ColumnMetadata("col", "int4", IsNumeric: true),
                    new ColumnMetadata("code", "text"),
                    new ColumnMetadata("message", "text"),
                ],
                Rows = diags.Select(d => new string?[]
                {
                    d.Severity.ToString(),
                    (d.Line + 1).ToString(CultureInfo.InvariantCulture),
                    (d.Character + 1).ToString(CultureInfo.InvariantCulture),
                    d.Code ?? "",
                    d.Message,
                }).ToList(),
            };

            ResultExporter.Write(table, OutputFormat.Table, Console.Out);
            return diags.Any(static d => d.Severity == SqlDiagnosticSeverity.Error) ? ExitError : ExitOk;
        });

        return lintCmd;
    }

    private static Command BuildHistoryCommand(Option<string?> configDirOption)
    {
        Option<string?> profileOpt = new("--profile", "-p") { Description = "Filter by profile name." };
        Option<string?> searchOpt = new("--search", "-s") { Description = "Filter by SQL substring." };
        Option<int> limitOpt = new("--limit", "-n")
        {
            Description = "Maximum entries to display.",
            DefaultValueFactory = _ => 25,
        };
        Option<string> formatOpt = new("--format", "-f")
        {
            Description = "Output format: table, json, jsonl.",
            DefaultValueFactory = _ => "table",
        };

        Command historyCmd = new("history", "Inspect recent query history");
        historyCmd.Options.Add(profileOpt);
        historyCmd.Options.Add(searchOpt);
        historyCmd.Options.Add(limitOpt);
        historyCmd.Options.Add(formatOpt);

        historyCmd.SetAction(parseResult =>
        {
            string? configDir = parseResult.GetValue(configDirOption);
            string? profile = parseResult.GetValue(profileOpt);
            string? search = parseResult.GetValue(searchOpt);
            int limit = parseResult.GetValue(limitOpt);
            string format = parseResult.GetValue(formatOpt) ?? "table";

            HistoryStore store = new(configDir);
            IReadOnlyList<QueryHistoryEntry> entries = store.ReadRecent(limit, profile, search);

            if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
            {
                Console.Out.WriteLine(JsonSerializer.Serialize(entries, MyDbJsonContext.Default.IReadOnlyListQueryHistoryEntry));
                return ExitOk;
            }

            if (format.Equals("jsonl", StringComparison.OrdinalIgnoreCase))
            {
                foreach (QueryHistoryEntry entry in entries)
                {
                    Console.Out.WriteLine(JsonSerializer.Serialize(entry, MyDbCompactJsonContext.Default.QueryHistoryEntry));
                }

                return ExitOk;
            }

            QueryResult table = new()
            {
                Columns =
                [
                    new ColumnMetadata("timestamp", "text"),
                    new ColumnMetadata("profile", "text"),
                    new ColumnMetadata("ok", "bool"),
                    new ColumnMetadata("rows", "int4", IsNumeric: true),
                    new ColumnMetadata("ms", "int8", IsNumeric: true),
                    new ColumnMetadata("sql", "text"),
                ],
                Rows = entries.Select(e => new string?[]
                {
                    e.Timestamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    e.Profile,
                    e.Ok ? "ok" : "err",
                    e.Rows.ToString(CultureInfo.InvariantCulture),
                    e.ElapsedMs.ToString(CultureInfo.InvariantCulture),
                    e.Sql,
                }).ToList(),
            };

            ResultExporter.Write(table, OutputFormat.Table, Console.Out);
            return ExitOk;
        });

        return historyCmd;
    }

    private static bool TryInferFormatFromPath(string path, out OutputFormat format)
    {
        string ext = Path.GetExtension(path);
        if (ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            format = OutputFormat.Xlsx;
            return true;
        }

        if (ext.Equals(".csv", StringComparison.OrdinalIgnoreCase))
        {
            format = OutputFormat.Csv;
            return true;
        }

        if (ext.Equals(".jsonl", StringComparison.OrdinalIgnoreCase))
        {
            format = OutputFormat.Jsonl;
            return true;
        }

        if (ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            format = OutputFormat.Json;
            return true;
        }

        if (ext.Equals(".md", StringComparison.OrdinalIgnoreCase))
        {
            format = OutputFormat.Markdown;
            return true;
        }

        format = OutputFormat.Table;
        return false;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void EmitWarnings(IReadOnlyList<string> warnings)
    {
        foreach (string warning in warnings)
        {
            Console.Error.WriteLine($"Warning: {warning}");
        }
    }
}
