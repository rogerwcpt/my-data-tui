using Microsoft.Data.Sqlite;
using MyDb.Core.Models;
using MyDb.Core.Providers;
using MyDb.Schema;

namespace MyDb.Sqlite;

/// <summary>
/// Introspects SQLite schemas (main + attached databases), tables, views, columns, PKs,
/// composite FKs (PRAGMA foreign_key_list), indexes (PRAGMA index_list/index_info), and triggers.
/// </summary>
public sealed class SqliteSchemaIntrospector : ISchemaIntrospector
{
    public async Task<SchemaSnapshot> IntrospectAsync(
        ConnectionProfile profile,
        string? passwordOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);

        string connString = SqliteConnectionStringFactory.Build(profile, readOnlyOverride: !profile.Database.Equals(":memory:", StringComparison.OrdinalIgnoreCase));
        await using SqliteConnection conn = new(connString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        return await IntrospectConnectionAsync(conn, profile.Database, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<SchemaSnapshot> IntrospectConnectionAsync(
        SqliteConnection conn,
        string databaseName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conn);

        List<string> schemas = [];
        await using (SqliteCommand dbCmd = new("PRAGMA database_list;", conn))
        await using (SqliteDataReader reader = await dbCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string schemaName = reader.GetString(1);
                if (!schemaName.Equals("temp", StringComparison.OrdinalIgnoreCase))
                {
                    schemas.Add(schemaName);
                }
            }
        }

        if (schemas.Count == 0)
        {
            schemas.Add("main");
        }

        List<TableInfo> tables = [];
        List<ForeignKeyInfo> foreignKeys = [];
        List<TriggerInfo> triggers = [];

        foreach (string schema in schemas)
        {
            string quotedSchema = QuoteIdent(schema);
            List<(string Name, RelationKind Kind)> relations = [];

            string masterSql = $"""
                SELECT name, type, tbl_name, sql
                FROM {quotedSchema}.sqlite_master
                WHERE type IN ('table', 'view', 'trigger')
                  AND name NOT LIKE 'sqlite_%'
                ORDER BY type, name;
                """;

            await using (SqliteCommand masterCmd = new(masterSql, conn))
            await using (SqliteDataReader reader = await masterCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    string name = reader.GetString(0);
                    string type = reader.GetString(1);
                    string tblName = reader.IsDBNull(2) ? name : reader.GetString(2);
                    string? ddl = reader.IsDBNull(3) ? null : reader.GetString(3);

                    if (type.Equals("table", StringComparison.OrdinalIgnoreCase))
                    {
                        relations.Add((name, RelationKind.Table));
                    }
                    else if (type.Equals("view", StringComparison.OrdinalIgnoreCase))
                    {
                        relations.Add((name, RelationKind.View));
                    }
                    else if (type.Equals("trigger", StringComparison.OrdinalIgnoreCase))
                    {
                        (string timing, string events) = ParseTriggerSummary(ddl);
                        triggers.Add(new TriggerInfo(schema, tblName, name, timing, events, "SQL"));
                    }
                }
            }

            foreach ((string relName, RelationKind kind) in relations)
            {
                string quotedRel = QuoteIdent(relName);
                List<ColumnInfo> cols = [];

                await using (SqliteCommand colCmd = new($"PRAGMA {quotedSchema}.table_info({quotedRel});", conn))
                await using (SqliteDataReader reader = await colCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        int cid = reader.GetInt32(0);
                        string colName = reader.GetString(1);
                        string colType = reader.IsDBNull(2) || string.IsNullOrWhiteSpace(reader.GetString(2))
                            ? "TEXT"
                            : reader.GetString(2);
                        bool notNull = reader.GetInt32(3) != 0;
                        string? dflt = reader.IsDBNull(4) ? null : reader.GetString(4);
                        bool isPk = reader.GetInt32(5) > 0;

                        cols.Add(new ColumnInfo(
                            Name: colName,
                            DataType: colType,
                            IsNullable: !notNull && !isPk,
                            IsPrimaryKey: isPk,
                            DefaultExpression: dflt,
                            Ordinal: cid + 1));
                    }
                }

                // Sample JSON keys for JSON-typed columns (capped at 5 rows for zero-overhead speed)
                for (int cIdx = 0; cIdx < cols.Count; cIdx++)
                {
                    if (cols[cIdx].DataType.Contains("json", StringComparison.OrdinalIgnoreCase))
                    {
                        IReadOnlyList<string> paths = await SampleJsonPathsAsync(conn, quotedSchema, quotedRel, cols[cIdx].Name, cancellationToken).ConfigureAwait(false);
                        if (paths.Count > 0)
                        {
                            cols[cIdx] = cols[cIdx] with { JsonPaths = paths };
                        }
                    }
                }

                List<IndexInfo> indexes = [];
                if (kind == RelationKind.Table)
                {
                    List<(string Name, bool Unique, string Origin)> rawIndexes = [];
                    await using (SqliteCommand idxListCmd = new($"PRAGMA {quotedSchema}.index_list({quotedRel});", conn))
                    await using (SqliteDataReader reader = await idxListCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                    {
                        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            string idxName = reader.GetString(1);
                            bool isUnique = reader.GetInt32(2) != 0;
                            string origin = reader.FieldCount > 3 && !reader.IsDBNull(3) ? reader.GetString(3) : "c";
                            rawIndexes.Add((idxName, isUnique, origin));
                        }
                    }

                    foreach ((string idxName, bool isUnique, string origin) in rawIndexes)
                    {
                        List<string> idxCols = [];
                        await using (SqliteCommand idxInfoCmd = new($"PRAGMA {quotedSchema}.index_info({QuoteIdent(idxName)});", conn))
                        await using (SqliteDataReader reader = await idxInfoCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                        {
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                if (!reader.IsDBNull(2))
                                {
                                    idxCols.Add(reader.GetString(2));
                                }
                            }
                        }

                        if (idxCols.Count > 0)
                        {
                            indexes.Add(new IndexInfo(
                                Name: idxName,
                                Columns: idxCols,
                                IsUnique: isUnique,
                                IsPrimary: origin.Equals("pk", StringComparison.OrdinalIgnoreCase)));
                        }
                    }

                    // Foreign keys (grouped by id, ordered by seq for composite FK support)
                    Dictionary<int, (string ToTable, List<(int Seq, string FromCol, string ToCol)> Pairs)> fkGroups = [];
                    await using (SqliteCommand fkCmd = new($"PRAGMA {quotedSchema}.foreign_key_list({quotedRel});", conn))
                    await using (SqliteDataReader reader = await fkCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                    {
                        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            int id = reader.GetInt32(0);
                            int seq = reader.GetInt32(1);
                            string toTable = reader.GetString(2);
                            string fromCol = reader.GetString(3);
                            string toCol = reader.IsDBNull(4) ? "id" : reader.GetString(4);

                            if (!fkGroups.TryGetValue(id, out var group))
                            {
                                group = (toTable, []);
                                fkGroups[id] = group;
                            }

                            group.Pairs.Add((seq, fromCol, toCol));
                        }
                    }

                    foreach ((int id, (string toTable, List<(int Seq, string FromCol, string ToCol)> pairs)) in fkGroups)
                    {
                        pairs.Sort(static (a, b) => a.Seq.CompareTo(b.Seq));
                        string fkName = $"fk_{relName}_{toTable}_{id}";
                        foreignKeys.Add(new ForeignKeyInfo(
                            Name: fkName,
                            FromSchema: schema,
                            FromTable: relName,
                            FromColumns: pairs.Select(static p => p.FromCol).ToList(),
                            ToSchema: schema,
                            ToTable: toTable,
                            ToColumns: pairs.Select(static p => p.ToCol).ToList()));
                    }
                }

                tables.Add(new TableInfo(schema, relName, kind, cols, indexes));
            }
        }

        tables.Sort(static (a, b) =>
        {
            int sc = string.Compare(a.Schema, b.Schema, StringComparison.OrdinalIgnoreCase);
            return sc != 0 ? sc : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        schemas.Sort(StringComparer.OrdinalIgnoreCase);

        return new SchemaSnapshot(
            databaseName,
            DateTimeOffset.UtcNow,
            schemas,
            tables,
            foreignKeys,
            triggers: triggers);
    }

    private static async Task<IReadOnlyList<string>> SampleJsonPathsAsync(
        SqliteConnection conn,
        string quotedSchema,
        string quotedRel,
        string colName,
        CancellationToken ct)
    {
        try
        {
            string quotedCol = QuoteIdent(colName);
            List<string?> samples = [];
            await using SqliteCommand cmd = new(
                $"SELECT {quotedCol} FROM {quotedSchema}.{quotedRel} WHERE {quotedCol} IS NOT NULL LIMIT 5;",
                conn);
            await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (!reader.IsDBNull(0))
                {
                    samples.Add(reader.GetValue(0)?.ToString());
                }
            }

            return JsonPathExtractor.ExtractPaths(samples);
        }
        catch (SqliteException)
        {
            return [];
        }
    }

    private static (string Timing, string Events) ParseTriggerSummary(string? ddl)
    {
        if (string.IsNullOrWhiteSpace(ddl))
        {
            return ("AFTER", "EVENT");
        }

        string upper = ddl.ToUpperInvariant();
        string timing = upper.Contains("INSTEAD OF", StringComparison.Ordinal) ? "INSTEAD OF"
            : upper.Contains("BEFORE", StringComparison.Ordinal) ? "BEFORE"
            : "AFTER";

        List<string> events = [];
        if (upper.Contains("INSERT", StringComparison.Ordinal))
        {
            events.Add("INSERT");
        }

        if (upper.Contains("UPDATE", StringComparison.Ordinal))
        {
            events.Add("UPDATE");
        }

        if (upper.Contains("DELETE", StringComparison.Ordinal))
        {
            events.Add("DELETE");
        }

        return (timing, events.Count > 0 ? string.Join(" OR ", events) : "EVENT");
    }

    private static string QuoteIdent(string ident)
        => "\"" + ident.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
