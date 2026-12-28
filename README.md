# mydb — Fast Multi-Dialect SQL TUI & Headless CLI (PostgreSQL & SQLite)

A fast, open-source .NET terminal database client (`mydb`) and companion headless CLI (`mydb-cli`) designed around DataGrip's daily querying loop — featuring **lock-free, foreign-key-aware `JOIN ... ON ...`, derived-table, correlated-subquery, and `jsonb` path autocompletion** that works mid-keystroke on incomplete SQL.

---

## Install

### NuGet tools (macOS, Linux, and Windows)

Install directly from [nuget.org](https://www.nuget.org/packages/my-data-tui) without downloading a release archive.

#### Prerequisites

- **Apple silicon macOS, Linux x64, or Windows x64.** (Windows 11 ARM64 can run the `win-x64` build under x64 emulation.)
- The **[.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)** for your operating system and CPU architecture.

#### Install and launch

```sh
# Interactive TUI (my-data-tui)
dotnet tool install --global my-data-tui
my-data-tui

# Headless CLI (mydb-cli)
dotnet tool install --global my-data-cli
mydb-cli --help
```

If `my-data-tui` or `mydb-cli` is not found on macOS/Linux, add `~/.dotnet/tools` to your `PATH` in `~/.zshrc` or `~/.bashrc` and open a new terminal:

```sh
export PATH="$PATH:$HOME/.dotnet/tools"
```

#### Update

```sh
dotnet tool update --global my-data-tui
dotnet tool update --global my-data-cli
```

### Homebrew (macOS & Linux)

Apple silicon macOS and Linux x64 (installs `my-data-tui`, a `mydb` alias, and `mydb-cli`):

```sh
brew trust rogerwcpt/my-data-tui
brew install rogerwcpt/my-data-tui/my-data-tui
my-data-tui
```

Homebrew asks for trust once. To upgrade later:

```sh
brew upgrade rogerwcpt/my-data-tui/my-data-tui
```

### Release archives (no .NET SDK required)

Download a self-contained single-file archive containing both `my-data-tui` and `mydb-cli` from the [latest release](https://github.com/rogerwcpt/weissdigital-my-data-tui/releases/latest):

- `my-data-tui-<version>-osx-arm64.tar.gz` — Apple silicon macOS
- `my-data-tui-<version>-linux-x64.tar.gz` — Linux x64
- `my-data-tui-<version>-win-x64.zip` — Windows x64 (Windows Terminal recommended)

Unpack the archive and put the folder on your `PATH`. Verify downloads against `SHA256SUMS` (`shasum -a 256 -c SHA256SUMS` or `sha256sum -c SHA256SUMS`). On macOS, a browser download is quarantined by Gatekeeper and can be cleared with:

```sh
xattr -d com.apple.quarantine my-data-tui mydb-cli
```

---

## Screenshots

Captured live against the bundled **Northwind** database on PostgreSQL 17 (`14` relations, `13` FKs).

### FK-Aware `JOIN` Autocompletion (`Ctrl+Space`)
Expanded Schema Explorer (`🔑` PK, `↗` FK, indexes, `/` live filter) with the floating completion popover ranking all 4 explicit Northwind FK `JOIN ... ON ...` snippets first.

![FK-Aware JOIN Autocompletion](docs/screenshots/01-fk-join-autocomplete.png)

### Live Multi-Table JOIN & Paged Results Grid (`F9`)
500-row paged streaming with `(+more: Ctrl+N)` indicator across Northwind's 2,155-row `order_details` join.

![Live Query Execution and Results Grid](docs/screenshots/02-join-results.png)

### Vertical `jsonb` Cell Inspector (`F7`)
Pretty-printed JSON/JSONB inspection paired with a vertical record view for wide tables.

![Vertical JSONB Cell Inspector](docs/screenshots/03-json-inspector.png)

### Full Result Set Streaming Export (`Ctrl+E`)
Stream the entire database result set (or loaded rows) in O(1) memory to CSV, Excel (`.xlsx`), JSON, JSONL, or Markdown.

![Full Result Set Streaming Export](docs/screenshots/04-export-modal.png)

### Query Plan Visualizer (`F11` / `Alt+E`)
Collapsible `EXPLAIN (ANALYZE, BUFFERS)` execution tree with actual timings, cost percentages, and node details.

![Query Plan Visualizer](docs/screenshots/05-explain-visualizer.png)

### Multi-Tab Editor & Destructive Query Guardrail
`UPDATE`/`DELETE` without a `WHERE` clause, `TRUNCATE`, and `DROP` require explicit confirmation with **Cancel** focused by default.

![Destructive Query Guardrail Modal](docs/screenshots/06-destructive-guardrail.png)

---

## Features

### Multi-Dialect Provider Architecture
- **PostgreSQL (`MyDb.Postgres`, Npgsql 11)**: Pooled `NpgsqlDataSource` for CLI and background introspection, dedicated per-tab connections preserving `search_path`, temp tables, and manual transactions, SSL/TLS modes, and PgBouncer toggle (`disablePooling` / `noResetOnClose`).
- **SQLite (`MyDb.Sqlite`, `Microsoft.Data.Sqlite`)**: Supports local `.db` files and `:memory:` databases with `PRAGMA` introspection (tables, views, composite FKs, indexes, triggers, sampled JSON keys), `PRAGMA query_only = ON` read-only enforcement, manual transactions, lazy pagination, and `EXPLAIN QUERY PLAN` tree visualization.
- **Pluggable Core (`IDatabaseProvider`, `ISchemaIntrospector`, `ITabSession`)**: Shared schema graph, completion engine, exporters, CLI, and TUI across dialects.

### Completion Engine v2 (`Ctrl+Space` or auto-trigger on `.` / JSON operators)
Introspects database metadata into an immutable in-memory `SchemaSnapshot` graph with zero DB round-trips on keystrokes (`< 5 ms` on 200-table schemas):
- **FK-Aware `JOIN` & `ON` Snippets**: Explicit outbound and inbound FKs emit complete snippets (`orders o ON o.user_id = u.id`), including composite multi-column FKs and collision-free short aliases (`order_items` → `oi`).
- **Implicit Naming Fallback & History Boost**: Suggests naming-convention joins (`customer_id` → `customers.id`, `category_id` → `categories.id`) when explicit FKs are omitted, and boosts recently joined pairs from local `history.jsonl`.
- **Derived Tables & Correlated Subqueries**: Infers projected columns and data types from `FROM (SELECT ...) sub` / nested subqueries (including `SELECT *` and `u.*`), links derived tables in `ON` clauses, and resolves outer aliases inside correlated `EXISTS` and scalar subqueries without sibling scope leakage.
- **JSON / JSONB Key & Path Completion**: Completes nested keys across PostgreSQL `->`, `->>`, `#>`, `#>>` chains and SQLite `json_extract(col, '$.path')` from schema-sampled JSON columns and live query results.
- **Built-In & User-Defined Function Signature Help**: Curated PostgreSQL & SQLite function catalog merged with introspected schema functions; displays live active-parameter and return-type hints in the TUI status bar (`ƒ date_trunc([field text], source timestamp|timestamptz) -> timestamptz`) and via `mydb-cli complete --signature`.
- **Optional `postgres-language-server` LSP Bridge**: Native AOT-ready JSON-RPC 2.0 client powering `mydb-cli lint` and optional debounced live SQL diagnostics in the TUI (`enableLanguageServer: true`).
- **Error-Tolerant PostgreSQL Lexer**: Handles CTEs, duplicate aliases, `$$`/`$tag$` dollar-quoting, nested `/* */` comments, and fuzzy matching (`u.em` → `u.email`).

> **macOS tip for `Ctrl+Space`**: If `Ctrl+Space` does not open the completion popup in your terminal, macOS's *"Select the previous input source"* shortcut may be intercepting it (disable it under **System Settings → Keyboard → Keyboard Shortcuts → Input Sources**). Dot-qualified (`u.`) and JSON-operator (`u.prefs ->> '`) auto-triggers still work automatically when `autoTriggerCompletion` is enabled.

### Interactive Three-Pane TUI (`mydb`)
- **Schema Explorer (`F2`, `F5`, `/`, `F10`)**: Collapsible tree with live `/` incremental filtering across schemas, tables, partitioned tables (`⊞`), views (`👁`), columns (`🔑` PK, `↗` FK, `?` nullable), indexes, triggers (`⚡`), functions/procedures (`ƒ`/`⚙`), enums (`◈`), and sequences (`#`). Press `F10` for quick actions (`Generate SELECT`, `CREATE TABLE` DDL summary, Copy qualified name).
- **Multi-Tab SQL Editor (`F3`, `Ctrl+T`/`W`, `Ctrl+S`/`L`, `Ctrl+O`, `Ctrl+F`)**: Built on `Terminal.Gui` v2.6 + `Terminal.Gui.Editor` with PostgreSQL `.xshd` syntax highlighting, dedicated per-tab sessions, automatic workspace restoration (`workspace.json`), folder-backed Saved Queries (`~/.config/mydb/queries/*.sql`), Find & Replace, and `$VISUAL`/`$EDITOR` handoff.
- **Execution, Transactions & Query Plans (`F9`/`Ctrl+Enter`, `Ctrl+K`, `Ctrl+N`, `F11`/`Alt+E`, `Alt+C`/`Alt+R`)**: Runs selection or statement at caret with server-side cancellation, DataGrip-style 500-row paging with `Ctrl+N` lazy streaming pagination (preserving active sort), live `[IN TX]` / `[TX ABORTED]` header badges with quick Commit/Rollback, and collapsible `EXPLAIN` / `EXPLAIN (ANALYZE, BUFFERS)` / SQLite `EXPLAIN QUERY PLAN` tree viewer.
- **Results Grid, Cell Inspector & Streaming Export (`F4`, `F6`, `F7`, `Ctrl+C`/`Y`, `Ctrl+E`)**: Virtualized sortable grid (`F6` Asc/Desc/Natural, numeric-aware with `NULL`s last), toggleable vertical Cell Inspector (`F7`) with pretty-printed JSON/JSONB, clipboard copy as cell/JSON/CSV/`INSERT INTO` (`Ctrl+Y`), and O(1)-memory streaming export (`Ctrl+E`) of either the **full database result set** or loaded rows to **CSV, Excel (`.xlsx`), JSON, JSONL, or Markdown**.
- **Profile Manager & Safety Guardrails (`Ctrl+P`)**: Add/Edit/Delete PostgreSQL & SQLite profiles with live **Test Connection**, ad-hoc Quick Connect, interactive password prompt with optional `~/.pgpass` (`0600`) storage, plaintext password rejection, per-profile `readOnly` enforcement, color-coded `[PG]`/`[SQLite]`/`[RO]` header badges, and destructive query confirmation (`UPDATE`/`DELETE` without `WHERE`, `TRUNCATE`, `DROP`) with **Cancel** focused by default.

### Headless CLI (`mydb-cli`)
- Shares `~/.config/mydb/profiles.json`, `settings.json`, and `history.jsonl` with `mydb`.
- Strictly separates data (`stdout`) from timing/warnings/errors (`stderr`).
- Native AOT-ready (`PublishAot=true`, zero reflection).
- Exit codes: `0` success, `1` runtime/SQL error, `2` usage/config error, `3` write-protection blocked (`readOnly` profile or missing `--allow-write`).

## Current Scope (`v0.3.0`) & Deferred Items

- **Supported dialects**: PostgreSQL and SQLite (MySQL and SQL Server are not yet implemented).
- **Deferred to v0.4.0+**: Built-in SSH tunneling, MCP server mode (`mydb-cli mcp`), safe PK-backed inline grid editing, ER diagrams, and visual schema diff.
- **Zero telemetry**.

---

## Architecture

```text
src/
├── MyDb.Core/        # Provider interfaces/registry, profiles, settings, JSONL history, safety guard, streaming/XLSX exporters
├── MyDb.Schema/      # Driver-free immutable SchemaSnapshot graph (O(1) table/FK lookups), DDL formatter, JsonPathExtractor
├── MyDb.Completion/  # Pure C# lexer, scope/subquery/JSONB analyzer, FK JOIN ranker, function catalog, LSP JSON-RPC bridge
├── MyDb.Postgres/    # Npgsql 11 provider: pooled executor, per-tab sessions, cancellation, pg_catalog introspector
├── MyDb.Sqlite/      # Microsoft.Data.Sqlite provider: file/:memory: execution, PRAGMA introspector, EXPLAIN QUERY PLAN
├── MyDb.Cli/         # Headless executable (`mydb-cli`, System.CommandLine 3, Native AOT-ready)
└── MyDb.Tui/         # Interactive TUI (`mydb`, Terminal.Gui v2.6 + Terminal.Gui.Editor)
```

See [docs/plan.md](docs/plan.md) for the full design and phased implementation roadmap.

---

## Configuration (`~/.config/mydb/`)

Configuration lives in `~/.config/mydb/` on Linux/macOS (`%APPDATA%\mydb\` on Windows), overridable via `MYDB_CONFIG_DIR` or `--config-dir`.

### `profiles.json`

Never store plaintext passwords in `profiles.json` (any `password` field is rejected with a warning). Use `passwordEnv`, `PGPASSWORD`, or `~/.pgpass` (written with `0600` permissions when saved from the TUI).

```json
{
  "defaultProfile": "local",
  "profiles": [
    {
      "name": "local",
      "dialect": "Postgres",
      "host": "127.0.0.1",
      "port": 5432,
      "database": "app_dev",
      "username": "postgres",
      "readOnly": false,
      "badgeColor": "green"
    },
    {
      "name": "prod-ro",
      "dialect": "Postgres",
      "host": "db.example.internal",
      "port": 5432,
      "database": "app_prod",
      "username": "readonly",
      "sslMode": "Require",
      "passwordEnv": "APP_PROD_DB_PASSWORD",
      "readOnly": true,
      "badgeColor": "red"
    },
    {
      "name": "local-sqlite",
      "dialect": "Sqlite",
      "database": "~/data/app.db",
      "readOnly": false
    }
  ]
}
```

### `settings.json`

```json
{
  "defaultMaxRows": 500,
  "commandTimeoutSeconds": 30,
  "theme": "dark",
  "autoTriggerCompletion": true,
  "inspectorVisible": false,
  "enableLanguageServer": false,
  "languageServerCommand": null
}
```

To enable live LSP diagnostics, install `postgres-language-server` (or `postgrestools`) on your `PATH` (or set `languageServerCommand` / `MYDB_PGLS_PATH`) and set `"enableLanguageServer": true`.

---

## Headless CLI (`mydb-cli`)

```bash
# List and validate connection profiles (PostgreSQL and SQLite)
mydb-cli profiles list
mydb-cli profiles validate

# Execute inline SQL or pipe from stdin (data on stdout, timing on stderr; default 500-row cap)
mydb-cli query -p prod-ro "SELECT id, email FROM users LIMIT 10" --format jsonl | jq .
mydb-cli query -p local-sqlite "SELECT * FROM orders" --all --format table

# Stream full database result set to CSV, Excel (.xlsx), JSON, JSONL, or Markdown
# (format is inferred automatically from --out extension if --format is omitted)
cat report.sql | mydb-cli query -p local --out report.csv
cat report.sql | mydb-cli query -p local --out report.xlsx

# Write protection (fails with exit code 3 on readOnly profiles or without --allow-write)
mydb-cli query -p local "UPDATE users SET active = false WHERE id = 42" --allow-write

# Inspect query execution plan (PostgreSQL EXPLAIN / ANALYZE+BUFFERS or SQLite EXPLAIN QUERY PLAN)
mydb-cli explain -p local "SELECT * FROM users u JOIN orders o ON o.user_id = u.id" --analyze
mydb-cli explain -p local-sqlite "SELECT * FROM orders WHERE user_id = 1"

# Inspect schema metadata
mydb-cli schema -p local --format table
mydb-cli schema -p local --table public.orders --format json

# Run Completion Engine v2 headlessly (FK JOINs, derived tables, JSONB paths, function signatures)
mydb-cli complete -p local --sql "SELECT * FROM users u JOIN " --cursor 27 --format json
mydb-cli complete -p local --sql "SELECT date_trunc('day', " --signature
mydb-cli complete --schema-file schema.json --sql "SELECT u.preferences ->> '" --format table

# Lint PostgreSQL SQL via optional postgres-language-server JSON-RPC bridge
mydb-cli lint "SELECT FROM users" --format table

# Search local append-only query history
mydb-cli history --profile local --search orders --limit 20
```

---

## TUI Keybinding Cheatsheet (`mydb`)

| Shortcut | Action |
|---|---|
| `Ctrl+Enter` / `F9` | Run selected SQL or statement at caret |
| `Ctrl+K` | Cancel currently running query or streaming export |
| `Ctrl+N` | Fetch next page of rows (lazy streaming pagination beyond cap) |
| `F11` / `Alt+E` | Query Plan Visualizer: `EXPLAIN` (estimated / SQLite query plan) / `EXPLAIN (ANALYZE, BUFFERS)` |
| `Alt+C` / `Alt+R` | Quick `COMMIT` / `ROLLBACK` when active tab is in a transaction (`[IN TX]` / `[TX ABORTED]`) |
| `Ctrl+Space` | Trigger Completion Engine v2 popup (`Tab`/`Enter` accept, `Esc` dismiss) |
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
| `Ctrl+E` | Export full database result set (or loaded rows) to CSV, XLSX, JSON, JSONL, or Markdown |
| `Ctrl+P` | Profile Manager (Add/Edit/Delete PostgreSQL & SQLite profiles, Test Connection, Quick Connect) |
| `F8` | Toggle dark / light theme preset |
| `Ctrl+Q` | Quit (persists open tabs, SQL buffers, and pane layout to `workspace.json`) |

---

## Building & Testing

### Prerequisites
- [.NET 10 SDK](https://dotnet.microsoft.com/) (required)
- **Docker** (optional — only needed for live PostgreSQL 17 Testcontainers integration tests)
- **`postgres-language-server`** (optional — only needed for live `mydb-cli lint` / TUI LSP diagnostics; the LSP protocol itself is tested headlessly in-process)

### 1. Build the Solution

```bash
dotnet build MyDb.sln
```

All projects build with `TreatWarningsAsErrors=true` and `AnalysisLevel=latest-recommended`.

### 2. Run All Headless Unit & SQLite Tests (No Docker / No TTY Required)

```bash
dotnet test MyDb.sln --filter "Category!=Integration"
```

This runs **162 headless tests** across all 5 test assemblies in under a second:

| Test Project | What It Verifies |
|---|---|
| `tests/MyDb.Core.Tests` | Profile validation (PostgreSQL & SQLite), plaintext password rejection, `~/.pgpass` upsert/lookup (`0600`), `DatabaseProviderRegistry`, `JsonPathExtractor`, `SqlSafetyClassifier`, `ExplainPlanParser`, `SavedQueryStore`, `WorkspaceStore`, `ResultClipboardFormatter`, and CSV/XLSX/JSON/JSONL/Markdown streaming exporters. |
| `tests/MyDb.Completion.Tests` | PostgreSQL lexer & statement splitter (`$$` dollar-quoting, nested comments), 200-table `< 5 ms` benchmark, FK `JOIN`/`ON` ranking, composite FKs, auto-aliasing, implicit naming joins, CTEs, derived tables, correlated subqueries, `jsonb`/`json` path completion (`->`, `->>`, `#>`, `#>>`, `json_extract`), function signature help, and full in-process LSP JSON-RPC handshake/diagnostics tests. |
| `tests/MyDb.Sqlite.Tests` | Real SQLite database end-to-end tests: `PRAGMA` introspection (tables, views, FKs, indexes, triggers, sampled JSON keys), read-only enforcement, `EXPLAIN QUERY PLAN` parsing, manual transactions, lazy pagination, full streaming CSV export, FK/JSON completion on live SQLite snapshots, and `mydb-cli` CLI invocations. |
| `tests/MyDb.Postgres.Tests` (unit) | Connection string & PgBouncer option builders, value formatting, transaction state transitions, and CLI exit-code `3` write-protection guardrails. |
| `tests/MyDb.Tui.Tests` | Headless TUI state tests: numeric/NULL result sorting, wide 45-column grids, JSONB vertical Cell Inspector, Schema Explorer tree & live `/` filter, DDL summary formatter, PostgreSQL `.xshd` syntax highlighting, `$EDITOR` helper, and `SqlEditorCompletionProvider` (FK joins, JSONB auto-trigger, function signature help). |

You can also run an individual test project directly:

```bash
dotnet test tests/MyDb.Completion.Tests/MyDb.Completion.Tests.csproj
dotnet test tests/MyDb.Sqlite.Tests/MyDb.Sqlite.Tests.csproj
dotnet test tests/MyDb.Core.Tests/MyDb.Core.Tests.csproj
dotnet test tests/MyDb.Tui.Tests/MyDb.Tui.Tests.csproj
```

### 3. Run Live PostgreSQL 17 Integration Tests (Requires Docker)

Uses `Testcontainers.PostgreSql` to spin up a disposable PostgreSQL 17 container and test real `pg_catalog` introspection, streaming queries, cancellation, transactions, `EXPLAIN (ANALYZE, BUFFERS)`, and `mydb-cli`:

```bash
dotnet test tests/MyDb.Postgres.Tests/MyDb.Postgres.Tests.csproj --filter "Category=Integration"
```

### 4. Verify Native AOT Publish (`mydb-cli`)

```bash
dotnet publish src/MyDb.Cli/MyDb.Cli.csproj -c Release -p:PublishAot=true -o ./artifacts/mydb-cli-aot
./artifacts/mydb-cli-aot/mydb-cli --help
```

### 5. Interactive Manual Smoke Testing (TUI & CLI)

```bash
# Launch interactive TUI (press Ctrl+P -> Quick Connect -> check SQLite -> ":memory:" to test without any DB server!)
dotnet run --project src/MyDb.Tui

# Or launch directly into a configured profile
dotnet run --project src/MyDb.Tui -- -p local

# Test CLI commands directly
dotnet run --project src/MyDb.Cli -- --help
dotnet run --project src/MyDb.Cli -- profiles list
```

If you have a local PostgreSQL instance, you can also load the bundled sample database in [resources/northwind.sql](resources/northwind.sql) to explore FK-aware `JOIN` completion, `EXPLAIN` plans, and exports interactively.

## Publish

A push to `main` runs the test suite on Windows and macOS and publishes the next patch release (`v0.3.0` initially, then `v0.3.1`, etc.). The release assets are `my-data-tui-<version>-osx-arm64.tar.gz`, `my-data-tui-<version>-linux-x64.tar.gz`, `my-data-tui-<version>-win-x64.zip`, and `SHA256SUMS`. Each archive bundles self-contained single-file builds of both `my-data-tui` and `mydb-cli`.

After the GitHub Release succeeds, the `NuGet` workflow automatically packs and publishes `my-data-tui` and `my-data-cli` to nuget.org using NuGet Trusted Publishing (`NuGet/login@v1`, `nuget` environment, and the `NUGET_USER` repository variable).

A local self-contained publish uses the same runtime identifiers:

```sh
dotnet publish src/MyDb.Tui/MyDb.Tui.csproj -c Release -r osx-arm64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
dotnet publish src/MyDb.Tui/MyDb.Tui.csproj -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
dotnet publish src/MyDb.Tui/MyDb.Tui.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
```

## License

MIT — see [LICENSE](LICENSE).
