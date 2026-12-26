using MyDb.Schema;

namespace MyDb.Completion.Tests;

internal static class TestSchemaFactory
{
    public static SchemaSnapshot CreateEcommerceSchema()
    {
        List<TableInfo> tables =
        [
            new("public", "users", RelationKind.Table,
            [
                new("id", "bigint", false, true, null, 1),
                new("email", "text", false, false, null, 2),
                new("full_name", "text", true, false, null, 3),
                new("created_at", "timestamptz", false, false, "now()", 4),
            ], []),
            new("public", "orders", RelationKind.Table,
            [
                new("id", "bigint", false, true, null, 1),
                new("user_id", "bigint", false, false, null, 2),
                new("total_cents", "integer", false, false, null, 3),
                new("status", "text", false, false, null, 4),
                new("customer_id", "bigint", true, false, null, 5), // implicit FK test (no FK constraint)
            ], []),
            new("public", "order_items", RelationKind.Table,
            [
                new("id", "bigint", false, true, null, 1),
                new("order_id", "bigint", false, false, null, 2),
                new("product_id", "bigint", false, false, null, 3),
                new("quantity", "integer", false, false, null, 4),
                new("unit_price", "numeric", false, false, null, 5),
            ], []),
            new("public", "products", RelationKind.Table,
            [
                new("id", "bigint", false, true, null, 1),
                new("sku", "text", false, false, null, 2),
                new("title", "text", false, false, null, 3),
                new("category_id", "bigint", true, false, null, 4), // implicit FK -> categories
            ], []),
            new("public", "customers", RelationKind.Table,
            [
                new("id", "bigint", false, true, null, 1),
                new("company_name", "text", false, false, null, 2),
            ], []),
            new("public", "categories", RelationKind.Table,
            [
                new("id", "bigint", false, true, null, 1),
                new("slug", "text", false, false, null, 2),
            ], []),
            new("public", "employees", RelationKind.Table,
            [
                new("id", "bigint", false, true, null, 1),
                new("manager_id", "bigint", true, false, null, 2),
                new("name", "text", false, false, null, 3),
            ], []),
            new("public", "tenants", RelationKind.Table,
            [
                new("tenant_id", "uuid", false, true, null, 1),
                new("invoice_id", "bigint", false, true, null, 2),
                new("amount", "numeric", false, false, null, 3),
            ], []),
            new("public", "tenant_invoice_lines", RelationKind.Table,
            [
                new("tenant_id", "uuid", false, true, null, 1),
                new("invoice_id", "bigint", false, true, null, 2),
                new("line_no", "integer", false, true, null, 3),
                new("description", "text", false, false, null, 4),
            ], []),
            new("public", "active_users_view", RelationKind.View,
            [
                new("id", "bigint", false, false, null, 1),
                new("email", "text", false, false, null, 2),
            ], []),
            new("analytics", "events", RelationKind.Table,
            [
                new("id", "bigint", false, true, null, 1),
                new("user_id", "bigint", false, false, null, 2),
                new("event_type", "text", false, false, null, 3),
                new("payload", "jsonb", true, false, null, 4),
            ], []),
            new("analytics", "sessions", RelationKind.Table,
            [
                new("id", "uuid", false, true, null, 1),
                new("event_id", "bigint", true, false, null, 2),
            ], []),
        ];

        List<ForeignKeyInfo> fks =
        [
            new("fk_orders_user", "public", "orders", ["user_id"], "public", "users", ["id"]),
            new("fk_order_items_order", "public", "order_items", ["order_id"], "public", "orders", ["id"]),
            new("fk_order_items_product", "public", "order_items", ["product_id"], "public", "products", ["id"]),
            new("fk_employees_manager", "public", "employees", ["manager_id"], "public", "employees", ["id"]),
            new("fk_tenant_lines_invoice", "public", "tenant_invoice_lines", ["tenant_id", "invoice_id"], "public", "tenants", ["tenant_id", "invoice_id"]),
            new("fk_events_user", "analytics", "events", ["user_id"], "public", "users", ["id"]),
        ];

        return new SchemaSnapshot("ecommerce", DateTimeOffset.UtcNow, ["public", "analytics"], tables, fks);
    }

    public static SchemaSnapshot CreateLargeSchema(int tableCount = 200)
    {
        List<TableInfo> tables = new(tableCount);
        List<ForeignKeyInfo> fks = new(tableCount);

        for (int i = 0; i < tableCount; i++)
        {
            string name = $"entity_{i:D3}";
            List<ColumnInfo> cols =
            [
                new("id", "bigint", false, true, null, 1),
                new("parent_id", "bigint", true, false, null, 2),
                new("code", "text", false, false, null, 3),
                new("name", "text", false, false, null, 4),
                new("status", "text", false, false, null, 5),
                new("created_at", "timestamptz", false, false, null, 6),
                new("updated_at", "timestamptz", false, false, null, 7),
                new("metadata", "jsonb", true, false, null, 8),
            ];
            tables.Add(new TableInfo("public", name, RelationKind.Table, cols, []));

            if (i > 0)
            {
                string parent = $"entity_{(i - 1):D3}";
                fks.Add(new ForeignKeyInfo($"fk_{name}_parent", "public", name, ["parent_id"], "public", parent, ["id"]));
            }
        }

        return new SchemaSnapshot("large_db", DateTimeOffset.UtcNow, ["public"], tables, fks);
    }
}
