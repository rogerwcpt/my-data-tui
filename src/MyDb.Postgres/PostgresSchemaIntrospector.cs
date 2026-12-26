using MyDb.Core.Models;
using MyDb.Schema;
using Npgsql;

namespace MyDb.Postgres;

/// <summary>
/// Introspects PostgreSQL metadata via 3 bulk pg_catalog round-trips into an immutable SchemaSnapshot.
/// </summary>
public sealed class PostgresSchemaIntrospector
{
    private const string SchemasAndRelationsSql = """
        SELECT n.nspname AS schema_name,
               c.relname AS rel_name,
               c.relkind::text AS rel_kind
        FROM pg_catalog.pg_namespace n
        LEFT JOIN pg_catalog.pg_class c
          ON c.relnamespace = n.oid
         AND c.relkind IN ('r', 'p', 'v', 'm', 'f')
        WHERE n.nspname NOT IN ('pg_catalog', 'information_schema')
          AND n.nspname NOT LIKE 'pg_toast%'
          AND n.nspname NOT LIKE 'pg_temp%'
        ORDER BY n.nspname, c.relname;
        """;

    private const string ColumnsAndPrimaryKeysSql = """
        SELECT n.nspname AS schema_name,
               c.relname AS rel_name,
               a.attname AS col_name,
               pg_catalog.format_type(a.atttypid, a.atttypmod) AS data_type,
               NOT a.attnotnull AS is_nullable,
               COALESCE(pk.is_pk, false) AS is_pk,
               pg_catalog.pg_get_expr(d.adbin, d.adrelid) AS default_expr,
               a.attnum AS ordinal
        FROM pg_catalog.pg_attribute a
        JOIN pg_catalog.pg_class c ON c.oid = a.attrelid
        JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
        LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
        LEFT JOIN LATERAL (
            SELECT true AS is_pk
            FROM pg_catalog.pg_constraint con
            WHERE con.conrelid = c.oid
              AND con.contype = 'p'
              AND a.attnum = ANY(con.conkey)
            LIMIT 1
        ) pk ON true
        WHERE a.attnum > 0
          AND NOT a.attisdropped
          AND c.relkind IN ('r', 'p', 'v', 'm', 'f')
          AND n.nspname NOT IN ('pg_catalog', 'information_schema')
          AND n.nspname NOT LIKE 'pg_toast%'
          AND n.nspname NOT LIKE 'pg_temp%'
        ORDER BY n.nspname, c.relname, a.attnum;
        """;

    private const string ForeignKeysSql = """
        SELECT con.conname AS fk_name,
               fn.nspname AS from_schema,
               fc.relname AS from_table,
               ARRAY(
                   SELECT fa.attname
                   FROM unnest(con.conkey) WITH ORDINALITY AS k(attnum, ord)
                   JOIN pg_catalog.pg_attribute fa
                     ON fa.attrelid = con.conrelid AND fa.attnum = k.attnum
                   ORDER BY k.ord
               ) AS from_cols,
               tn.nspname AS to_schema,
               tc.relname AS to_table,
               ARRAY(
                   SELECT ta.attname
                   FROM unnest(con.confkey) WITH ORDINALITY AS k(attnum, ord)
                   JOIN pg_catalog.pg_attribute ta
                     ON ta.attrelid = con.confrelid AND ta.attnum = k.attnum
                   ORDER BY k.ord
               ) AS to_cols
        FROM pg_catalog.pg_constraint con
        JOIN pg_catalog.pg_class fc ON fc.oid = con.conrelid
        JOIN pg_catalog.pg_namespace fn ON fn.oid = fc.relnamespace
        JOIN pg_catalog.pg_class tc ON tc.oid = con.confrelid
        JOIN pg_catalog.pg_namespace tn ON tn.oid = tc.relnamespace
        WHERE con.contype = 'f'
          AND fn.nspname NOT IN ('pg_catalog', 'information_schema')
          AND fn.nspname NOT LIKE 'pg_toast%'
          AND fn.nspname NOT LIKE 'pg_temp%'
        ORDER BY fn.nspname, fc.relname, con.conname;
        """;

    private const string IndexesSql = """
        SELECT n.nspname AS schema_name,
               t.relname AS table_name,
               ic.relname AS index_name,
               ix.indisunique AS is_unique,
               ix.indisprimary AS is_primary,
               ARRAY(
                   SELECT a.attname
                   FROM unnest(ix.indkey::int2[]) WITH ORDINALITY AS k(attnum, ord)
                   JOIN pg_catalog.pg_attribute a
                     ON a.attrelid = t.oid AND a.attnum = k.attnum
                   WHERE k.attnum > 0
                   ORDER BY k.ord
               ) AS idx_cols
        FROM pg_catalog.pg_index ix
        JOIN pg_catalog.pg_class t ON t.oid = ix.indrelid
        JOIN pg_catalog.pg_class ic ON ic.oid = ix.indexrelid
        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace
        WHERE n.nspname NOT IN ('pg_catalog', 'information_schema')
          AND n.nspname NOT LIKE 'pg_toast%'
          AND n.nspname NOT LIKE 'pg_temp%'
        ORDER BY n.nspname, t.relname, ic.relname;
        """;

    private readonly PostgresQueryExecutor _executor;

    public PostgresSchemaIntrospector(PostgresQueryExecutor executor)
    {
        ArgumentNullException.ThrowIfNull(executor);
        _executor = executor;
    }

    public async Task<SchemaSnapshot> IntrospectAsync(
        ConnectionProfile profile,
        string? passwordOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);

        NpgsqlDataSource dataSource = _executor.GetDataSource(profile, passwordOverride);
        await using NpgsqlConnection conn = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        HashSet<string> schemas = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, (string Schema, string Name, RelationKind Kind)> relations = new(StringComparer.OrdinalIgnoreCase);

        // Round-trip 1: schemas and relations
        await using (NpgsqlCommand cmd = new(SchemasAndRelationsSql, conn))
        await using (NpgsqlDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string schema = reader.GetString(0);
                schemas.Add(schema);

                if (!reader.IsDBNull(1))
                {
                    string relName = reader.GetString(1);
                    string relKind = reader.GetString(2);
                    RelationKind kind = relKind switch
                    {
                        "v" => RelationKind.View,
                        "m" => RelationKind.MaterializedView,
                        "f" => RelationKind.ForeignTable,
                        _ => RelationKind.Table,
                    };

                    relations[$"{schema}.{relName}"] = (schema, relName, kind);
                }
            }
        }

        // Round-trip 2: columns + PK flags
        Dictionary<string, List<ColumnInfo>> columnsByTable = new(StringComparer.OrdinalIgnoreCase);
        await using (NpgsqlCommand cmd = new(ColumnsAndPrimaryKeysSql, conn))
        await using (NpgsqlDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string key = $"{reader.GetString(0)}.{reader.GetString(1)}";
                if (!columnsByTable.TryGetValue(key, out List<ColumnInfo>? cols))
                {
                    cols = [];
                    columnsByTable[key] = cols;
                }

                cols.Add(new ColumnInfo(
                    Name: reader.GetString(2),
                    DataType: reader.GetString(3),
                    IsNullable: reader.GetBoolean(4),
                    IsPrimaryKey: reader.GetBoolean(5),
                    DefaultExpression: reader.IsDBNull(6) ? null : reader.GetString(6),
                    Ordinal: reader.GetInt16(7)));
            }
        }

        // Round-trip 3: foreign keys + indexes (combined batch on same connection)
        List<ForeignKeyInfo> foreignKeys = [];
        Dictionary<string, List<IndexInfo>> indexesByTable = new(StringComparer.OrdinalIgnoreCase);

        await using (NpgsqlCommand cmd = new(ForeignKeysSql + "\n" + IndexesSql, conn))
        await using (NpgsqlDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                foreignKeys.Add(new ForeignKeyInfo(
                    Name: reader.GetString(0),
                    FromSchema: reader.GetString(1),
                    FromTable: reader.GetString(2),
                    FromColumns: reader.GetFieldValue<string[]>(3),
                    ToSchema: reader.GetString(4),
                    ToTable: reader.GetString(5),
                    ToColumns: reader.GetFieldValue<string[]>(6)));
            }

            if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    string key = $"{reader.GetString(0)}.{reader.GetString(1)}";
                    if (!indexesByTable.TryGetValue(key, out List<IndexInfo>? idxList))
                    {
                        idxList = [];
                        indexesByTable[key] = idxList;
                    }

                    idxList.Add(new IndexInfo(
                        Name: reader.GetString(2),
                        Columns: reader.GetFieldValue<string[]>(5),
                        IsUnique: reader.GetBoolean(3),
                        IsPrimary: reader.GetBoolean(4)));
                }
            }
        }

        List<TableInfo> tables = new(relations.Count);
        foreach ((string key, (string schema, string name, RelationKind kind)) in relations)
        {
            IReadOnlyList<ColumnInfo> cols = columnsByTable.TryGetValue(key, out List<ColumnInfo>? colList) ? colList : [];
            IReadOnlyList<IndexInfo> idxs = indexesByTable.TryGetValue(key, out List<IndexInfo>? idxList) ? idxList : [];
            tables.Add(new TableInfo(schema, name, kind, cols, idxs));
        }

        tables.Sort(static (a, b) =>
        {
            int sc = string.Compare(a.Schema, b.Schema, StringComparison.OrdinalIgnoreCase);
            return sc != 0 ? sc : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        List<string> orderedSchemas = [.. schemas];
        orderedSchemas.Sort(StringComparer.OrdinalIgnoreCase);

        return new SchemaSnapshot(profile.Database, DateTimeOffset.UtcNow, orderedSchemas, tables, foreignKeys);
    }
}
