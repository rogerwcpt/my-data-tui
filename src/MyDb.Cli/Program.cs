using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using MyDb.Completion;
using MyDb.Core.Config;
using MyDb.Core.Export;
using MyDb.Core.History;
using MyDb.Core.Models;
using MyDb.Core.Safety;
using MyDb.Core.Serialization;
using MyDb.Postgres;
using MyDb.Schema;

namespace MyDb.Cli;

public static class Program
{
    public const int ExitOk = 0;
    public const int ExitError = 1;
    public const int ExitUsage = 2;
    public const int ExitWriteBlocked = 3;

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

        RootCommand root = new("mydb-cli — Headless PostgreSQL CLI sharing profiles with mydb TUI");
        root.Options.Add(configDirOption);

        root.Subcommands.Add(BuildProfilesCommand(configDirOption));
        root.Subcommands.Add(BuildQueryCommand(configDirOption));
        root.Subcommands.Add(BuildExplainCommand(configDirOption));
        root.Subcommands.Add(BuildSchemaCommand(configDirOption));
        root.Subcommands.Add(BuildCompleteCommand(configDirOption));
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
                    p.Host,
                    p.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    p.Database,
                    p.Username,
                    p.ReadOnly ? "true" : "false",
                    p.SslMode ?? "Prefer",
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
            Description = "Output format: table, json, jsonl, csv, markdown.",
            DefaultValueFactory = _ => "table",
        };

        Option<string?> outOpt = new("--out", "-o")
        {
            Description = "Write formatted output to file instead of stdout.",
        };

        Option<int?> maxRowsOpt = new("--max-rows")
        {
            Description = "Maximum number of rows to fetch.",
        };

        Option<int?> timeoutOpt = new("--timeout")
        {
            Description = "Command timeout in seconds.",
        };

        Option<bool> allowWriteOpt = new("--allow-write")
        {
            Description = "Allow write or DDL statements on non-read-only profiles.",
        };

        Command queryCmd = new("query", "Execute SQL against a PostgreSQL profile");
        queryCmd.Arguments.Add(sqlArg);
        queryCmd.Options.Add(profileOpt);
        queryCmd.Options.Add(formatOpt);
        queryCmd.Options.Add(outOpt);
        queryCmd.Options.Add(maxRowsOpt);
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

            string formatStr = parseResult.GetValue(formatOpt) ?? "table";
            if (!Enum.TryParse<OutputFormat>(formatStr, ignoreCase: true, out OutputFormat format))
            {
                Console.Error.WriteLine($"Error: Unknown format '{formatStr}'. Use table, json, jsonl, csv, or markdown.");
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
            int maxRows = parseResult.GetValue(maxRowsOpt) ?? settings.DefaultMaxRows;
            int timeout = parseResult.GetValue(timeoutOpt) ?? settings.CommandTimeoutSeconds;
            string? outPath = parseResult.GetValue(outOpt);

            HistoryStore historyStore = new(configDir);
            await using PostgresQueryExecutor executor = new();

            try
            {
                QueryExecutionOptions options = new(
                    MaxRows: maxRows,
                    CommandTimeoutSeconds: timeout,
                    ReadOnly: profile.ReadOnly || !allowWrite);

                QueryResult result = await executor.ExecuteAsync(profile, sql, options, cancellationToken: ct).ConfigureAwait(false);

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

                if (!string.IsNullOrWhiteSpace(outPath))
                {
                    await using StreamWriter fw = new(outPath, append: false);
                    ResultExporter.Write(result, format, fw);
                }
                else
                {
                    ResultExporter.Write(result, format, Console.Out);
                }

                string truncNote = result.WasTruncated ? $" (truncated at {maxRows} rows)" : string.Empty;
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
        Option<bool> analyzeOpt = new("--analyze", "-a") { Description = "Run EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) to capture live timings." };
        Option<bool> allowWriteOpt = new("--allow-write") { Description = "Allow EXPLAIN ANALYZE on write statements on non-read-only profiles." };
        Option<string> formatOpt = new("--format", "-f")
        {
            Description = "Output format: tree or json.",
            DefaultValueFactory = _ => "tree",
        };
        Option<int?> timeoutOpt = new("--timeout") { Description = "Command timeout in seconds." };

        Command explainCmd = new("explain", "Run PostgreSQL EXPLAIN (FORMAT JSON) and render a cost/timing tree");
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

            await using PostgresQueryExecutor executor = new();
            try
            {
                MyDb.Core.Explain.ExplainPlanResult plan = await executor.ExplainAsync(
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

        Command schemaCmd = new("schema", "Inspect PostgreSQL schema metadata (tables, views, columns, FKs, indexes)");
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

            await using PostgresQueryExecutor executor = new();
            PostgresSchemaIntrospector introspector = new(executor);

            try
            {
                SchemaSnapshot snapshot = await introspector.IntrospectAsync(profile, cancellationToken: ct).ConfigureAwait(false);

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

        Command completeCmd = new("complete", "Run the FK-aware SQL completion engine headlessly at a cursor offset");
        completeCmd.Options.Add(profileOpt);
        completeCmd.Options.Add(schemaFileOpt);
        completeCmd.Options.Add(sqlOpt);
        completeCmd.Options.Add(cursorOpt);
        completeCmd.Options.Add(limitOpt);
        completeCmd.Options.Add(formatOpt);

        completeCmd.SetAction(async (parseResult, ct) =>
        {
            string? configDir = parseResult.GetValue(configDirOption);
            string? requestedProfile = parseResult.GetValue(profileOpt);
            string? schemaFile = parseResult.GetValue(schemaFileOpt);
            string sql = parseResult.GetValue(sqlOpt) ?? string.Empty;
            int cursor = parseResult.GetValue(cursorOpt) ?? sql.Length;
            int limit = parseResult.GetValue(limitOpt);
            string format = parseResult.GetValue(formatOpt) ?? "table";

            SchemaSnapshot snapshot;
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

                await using PostgresQueryExecutor executor = new();
                PostgresSchemaIntrospector introspector = new(executor);
                snapshot = await introspector.IntrospectAsync(profile, cancellationToken: ct).ConfigureAwait(false);
            }

            HistoryStore historyStore = new(configDir);
            IReadOnlyList<QueryHistoryEntry> recent = historyStore.ReadRecent(200, profile: requestedProfile);
            IReadOnlyDictionary<(string TableA, string TableB), int> joinPairs =
                SqlScopeAnalyzer.ExtractJoinedTablePairs(recent.Select(static r => r.Sql));

            IReadOnlyList<CompletionItem> items = SqlCompletionEngine.Complete(
                sql,
                cursor,
                snapshot,
                new CompletionOptions { MaxItems = limit, RecentJoinPairs = joinPairs });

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
                    e.Timestamp.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
                    e.Profile,
                    e.Ok ? "ok" : "err",
                    e.Rows.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    e.ElapsedMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    e.Sql,
                }).ToList(),
            };

            ResultExporter.Write(table, OutputFormat.Table, Console.Out);
            return ExitOk;
        });

        return historyCmd;
    }

    private static void EmitWarnings(IReadOnlyList<string> warnings)
    {
        foreach (string w in warnings)
        {
            Console.Error.WriteLine($"Warning: {w}");
        }
    }
}
