using System.Globalization;
using System.Text;

namespace MyDb.Schema;

/// <summary>
/// Generates PostgreSQL DDL summaries and formatted SELECT queries directly from an immutable SchemaSnapshot
/// with zero extra database round-trips.
/// </summary>
public static class DdlSummaryFormatter
{
    public static string FormatTableDdl(SchemaSnapshot snapshot, TableInfo table)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(table);

        StringBuilder sb = new();
        string relationKeyword = table.Kind switch
        {
            RelationKind.View => "VIEW",
            RelationKind.MaterializedView => "MATERIALIZED VIEW",
            RelationKind.ForeignTable => "FOREIGN TABLE",
            _ => "TABLE",
        };

        sb.AppendLine(CultureInfo.InvariantCulture, $"-- {relationKeyword} {table.FullName} (DDL summary from pg_catalog)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"CREATE {relationKeyword} {table.FullName} (");

        List<string> definitions = [];
        List<string> pkColumns = [];

        foreach (ColumnInfo col in table.Columns)
        {
            StringBuilder colLine = new();
            colLine.Append("    ");
            colLine.Append(col.Name);
            colLine.Append(' ');
            colLine.Append(col.DataType);
            if (!col.IsNullable)
            {
                colLine.Append(" NOT NULL");
            }

            if (!string.IsNullOrWhiteSpace(col.DefaultExpression))
            {
                colLine.Append(" DEFAULT ");
                colLine.Append(col.DefaultExpression);
            }

            definitions.Add(colLine.ToString());
            if (col.IsPrimaryKey)
            {
                pkColumns.Add(col.Name);
            }
        }

        if (pkColumns.Count > 0)
        {
            definitions.Add($"    PRIMARY KEY ({string.Join(", ", pkColumns)})");
        }

        IReadOnlyList<ForeignKeyInfo> outboundFks = snapshot.GetOutboundForeignKeys(table);
        foreach (ForeignKeyInfo fk in outboundFks)
        {
            string fromCols = string.Join(", ", fk.FromColumns);
            string toCols = string.Join(", ", fk.ToColumns);
            definitions.Add($"    CONSTRAINT {fk.Name} FOREIGN KEY ({fromCols}) REFERENCES {fk.ToFullName} ({toCols})");
        }

        for (int i = 0; i < definitions.Count; i++)
        {
            string comma = i < definitions.Count - 1 ? "," : string.Empty;
            sb.AppendLine(CultureInfo.InvariantCulture, $"{definitions[i]}{comma}");
        }

        sb.AppendLine(");");

        // Non-primary indexes
        foreach (IndexInfo idx in table.Indexes)
        {
            if (idx.IsPrimary)
            {
                continue;
            }

            string unique = idx.IsUnique ? "UNIQUE " : string.Empty;
            sb.AppendLine(CultureInfo.InvariantCulture, $"CREATE {unique}INDEX {idx.Name} ON {table.FullName} ({string.Join(", ", idx.Columns)});");
        }

        // Inbound FK references comment for quick navigation
        IReadOnlyList<ForeignKeyInfo> inboundFks = snapshot.GetInboundForeignKeys(table);
        if (inboundFks.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("-- Referenced by (inbound FKs):");
            foreach (ForeignKeyInfo fk in inboundFks)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"--   {fk.FromFullName} ({string.Join(", ", fk.FromColumns)}) -> {table.Name} ({string.Join(", ", fk.ToColumns)}) [{fk.Name}]");
            }
        }

        return sb.ToString();
    }

    public static string GenerateSelectQuery(TableInfo table, int limit = 100)
    {
        ArgumentNullException.ThrowIfNull(table);

        string refName = table.Schema.Equals("public", StringComparison.OrdinalIgnoreCase)
            ? table.Name
            : table.FullName;

        if (table.Columns.Count == 0)
        {
            return $"SELECT *\nFROM {refName}\nLIMIT {limit};\n";
        }

        string cols = string.Join(",\n    ", table.Columns.Select(static c => c.Name));
        return $"SELECT\n    {cols}\nFROM {refName}\nLIMIT {limit};\n";
    }
}
