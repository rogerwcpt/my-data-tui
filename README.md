# mydb — Fast PostgreSQL TUI & Headless CLI

A fast, open-source .NET terminal database client (`mydb`) and companion headless CLI (`mydb-cli`) designed around DataGrip's daily querying loop — featuring **lock-free, foreign-key-aware `JOIN ... ON ...` autocompletion** that works mid-keystroke on incomplete SQL.

---

## Screenshots

### FK-Aware `JOIN` Autocompletion (`Ctrl+Space`)
Expanded Schema Explorer (`🔑` PK, `↗` FK, `?` nullable, indexes) with the floating completion popover ranking explicit FK `JOIN ... ON ...` snippets first.

![FK-Aware JOIN Autocompletion](docs/screenshots/01-fk-join-autocomplete.png)

### Live Query Execution & Virtualized Results Grid (`F9`)
![Live Query Execution and Results Grid](docs/screenshots/02-join-results.png)

### Vertical `jsonb` Cell Inspector (`F7`)
Pretty-printed JSON/JSONB inspection paired with a vertical record view for wide tables.

![Vertical JSONB Cell Inspector](docs/screenshots/03-json-inspector.png)

### Multi-Tab Editor & Destructive Query Guardrail
`UPDATE`/`DELETE` without a `WHERE` clause, `TRUNCATE`, and `DROP` require explicit confirmation with **Cancel** focused by default.

![Destructive Query Guardrail Modal](docs/screenshots/04-destructive-guardrail.png)

---

## Highlights

- **FK-Aware `JOIN` & `ON` Autocompletion**: Introspects `pg_catalog` in 3 bulk queries into an immutable in-memory `SchemaSnapshot` graph. Zero database round-trips on keystrokes; `< 5 ms` on 200-table schemas.
  - Explicit outbound and inbound FKs emit complete snippets (`orders o ON o.user_id = u.id`), including composite multi-column FKs and collision-free short aliases (`order_items` → `oi`).
  - Implicit naming-convention fallback (`customer_id` → `customers.id`, `category_id` → `categories.id`) when databases omit FK constraints.
  - Recently joined table pairs boosted from local `history.jsonl`.
  - Error-tolerant PostgreSQL lexer supporting CTEs, duplicate aliases, `$$`/`$tag$` dollar-quoting, nested `/* */` comments, and fuzzy matching (`u.em` → `u.email`).
- **Three-Pane Interactive TUI (`mydb`)**: Built on `Terminal.Gui` v2 and `Terminal.Gui.Editor` with PostgreSQL `.xshd` syntax highlighting, collapsible schema tree (PK/FK/type markers + indexes), multi-tab SQL editor (dedicated per-tab connection preserving `search_path`, temp tables, and manual transactions), virtualized sortable results grid, and a toggleable vertical Cell Inspector with pretty-printed JSON/JSONB.
- **Script- & Agent-Friendly CLI (`mydb-cli`)**: Shares `~/.config/mydb/profiles.json` and `history.jsonl`. Writes query/schema/completion data strictly to `stdout` and timing/warnings/errors to `stderr`, with exit code `3` for write-protection violations.
- **Safety Guardrails**: Per-profile `readOnly` enforcement (both SQL classifier and PostgreSQL `READ ONLY` session/transaction), confirmation modal before `UPDATE`/`DELETE` without `WHERE`, `TRUNCATE`, or `DROP`, persistent connection/read-only header badges, and plaintext password rejection.

## What It Is Not (v0.1.0 Scope)

- **PostgreSQL only** (no MySQL, SQLite, or SQL Server yet).
- **No ER diagrams, visual schema diff, inline grid editing, or ORM.**
- **No built-in SSH tunneling or OS keychain shims** — reuses standard PostgreSQL `.pgpass` / `PGPASSFILE`, `PGPASSWORD`, `passwordEnv`, or interactive TUI password prompt.
- **Zero telemetry.**

---

## Architecture

```text
src/
├── MyDb.Core/        # Profiles, settings, JSONL history, SQL safety guard, CSV/JSON/JSONL/MD/Table exporters
├── MyDb.Schema/      # Driver-free immutable SchemaSnapshot graph (O(1) table & inbound/outbound FK lookups)
├── MyDb.Completion/  # Pure C# PG lexer, statement splitter, CTE/alias scope tracker, FK JOIN/ON ranker
├── MyDb.Postgres/    # Npgsql 11 pooled executor, per-tab sessions, server-side cancellation, pg_catalog introspector
├── MyDb.Cli/         # Headless executable (`mydb-cli`, System.CommandLine 3, AOT-ready)
└── MyDb.Tui/         # Interactive TUI (`mydb`, Terminal.Gui v2.6 + Terminal.Gui.Editor)
```

See [docs/plan.md](docs/plan.md) for the full design and phased implementation roadmap.

---

## Configuration (`~/.config/mydb/`)

Configuration lives in `~/.config/mydb/` on Linux/macOS (`%APPDATA%\mydb\` on Windows), overridable via `MYDB_CONFIG_DIR` or `--config-dir`.

### `profiles.json`

Never store plaintext passwords in `profiles.json` (any `password` field is rejected with a warning). Use `passwordEnv`, `PGPASSWORD`, or `~/.pgpass`.

```json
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
```

### `settings.json`

```json
{
  "defaultMaxRows": 1000,
  "commandTimeoutSeconds": 30,
  "theme": "dark",
  "autoTriggerCompletion": true,
  "inspectorVisible": false
}
```

---

## Headless CLI (`mydb-cli`)

```bash
# List and validate connection profiles
mydb-cli profiles list
mydb-cli profiles validate

# Execute inline SQL or pipe from stdin (data on stdout, timing on stderr)
mydb-cli query -p prod-ro "SELECT id, email FROM users LIMIT 10" --format jsonl | jq .
cat report.sql | mydb-cli query -p local --format csv --out report.csv

# Write protection (fails with exit code 3 on readOnly profiles or without --allow-write)
mydb-cli query -p local "UPDATE users SET active = false WHERE id = 42" --allow-write

# Inspect PostgreSQL query execution plan (estimated or ANALYZE + BUFFERS)
mydb-cli explain -p local "SELECT * FROM users u JOIN orders o ON o.user_id = u.id" --analyze

# Inspect PostgreSQL schema metadata
mydb-cli schema -p local --format table
mydb-cli schema -p local --table public.orders --format json

# Debug the FK-aware completion engine headlessly
mydb-cli complete -p local --sql "SELECT * FROM users u JOIN " --cursor 27 --format json

# Search local append-only query history
mydb-cli history --profile local --search orders --limit 20
```

---

## TUI Keybinding Cheatsheet (`mydb`)

| Shortcut | Action |
|---|---|
| `Ctrl+Enter` / `F9` | Run selected SQL or statement at caret |
| `Ctrl+K` | Cancel currently running query (server-side cancel) |
| `Ctrl+N` | Fetch next page of rows (lazy streaming pagination beyond cap) |
| `F11` / `Alt+E` | Query Plan Visualizer: `EXPLAIN` (estimated) / `EXPLAIN (ANALYZE, BUFFERS)` |
| `Alt+C` / `Alt+R` | Quick `COMMIT` / `ROLLBACK` when active tab is in a transaction (`[IN TX]` / `[TX ABORTED]`) |
| `Ctrl+Space` | Trigger FK-aware autocomplete popup (`Tab`/`Enter` accept, `Esc` dismiss) |
| `Ctrl+T` / `Ctrl+W` | New query tab / Close active tab |
| `Ctrl+S` / `Ctrl+L` | Save active query to `~/.config/mydb/queries/*.sql` / Open saved query browser |
| `Ctrl+F` | Find & Replace in active editor |
| `Ctrl+O` | Open active SQL buffer in `$VISUAL` / `$EDITOR` |
| `F2` / `F3` / `F4` | Focus Schema Explorer / SQL Editor / Results Grid |
| `/` (in Schema Tree) | Live-filter schemas, tables, views, columns, functions, enums, sequences, triggers (`Esc` clears) |
| `F10` | Schema quick actions: Generate `SELECT`, Inspect `CREATE TABLE` DDL summary, Copy qualified name |
| `F5` | Refresh schema explorer in background |
| `Ctrl+B` | Toggle Schema Explorer sidebar |
| `F6` | Sort results by active column (Asc → Desc → Natural) |
| `F7` | Toggle vertical Cell Inspector (pretty JSON/JSONB + vertical record view) |
| `Ctrl+Y` | Copy selected cell or row as JSON, CSV, or `INSERT INTO ...` (`Ctrl+C` in grid copies cell) |
| `Ctrl+R` | Searchable query history modal |
| `Ctrl+E` | Export active results to CSV, JSON, JSONL, or Markdown |
| `Ctrl+P` | Profile Manager (Add, Edit, Delete, Test Connection, Quick Connect) |
| `F8` | Toggle dark / light theme preset |
| `Ctrl+Q` | Quit (persists open tabs, SQL buffers, and pane layout to `workspace.json`) |

---

## Building & Testing

Requires [.NET 10 SDK](https://dotnet.microsoft.com/) (and Docker for PostgreSQL integration tests).

```bash
# Build everything
dotnet build MyDb.sln

# Run all headless unit tests (Core, Completion, Postgres/CLI unit, TUI state)
dotnet test MyDb.sln --filter "Category!=Integration"

# Run real PostgreSQL Testcontainers integration tests
dotnet test tests/MyDb.Postgres.Tests/MyDb.Postgres.Tests.csproj --filter "Category=Integration"

# Launch interactive TUI
dotnet run --project src/MyDb.Tui -- -p local

# Run headless CLI
dotnet run --project src/MyDb.Cli -- --help
```

## License

MIT — see [LICENSE](LICENSE).