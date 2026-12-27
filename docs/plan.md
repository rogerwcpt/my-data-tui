# MyDb (`mydb` / `mydb-cli`) — Implementation Plan

A fast, open-source .NET TUI PostgreSQL client and companion headless CLI featuring DataGrip-grade, foreign-key-aware `JOIN` and column autocompletion.

---

## 1. Product Philosophy & v0.1.0 Scope

Target DataGrip's **80/20 daily querying loop** (schema explorer, multi-tab SQL editor, instant smart autocomplete, virtualized results grid, vertical cell inspector, export, query history) with a single signature differentiator: **lock-free, FK-aware `JOIN ... ON ...` completion that works on incomplete SQL mid-keystroke**.

### In Scope (v0.1.0) vs. Explicitly Deferred (v0.2+)

| Area | In Scope (v0.1.0) | Explicitly Deferred (v0.2+) |
|---|---|---|
| **Database & Auth** | PostgreSQL only. Named profiles; passwords via `.pgpass` / `PGPASSFILE`, `PGPASSWORD`, env-var reference (`passwordEnv`), or interactive TUI prompt; SSL/TLS; PgBouncer toggle. | MySQL, SQLite, SQL Server; built-in SSH tunneling; OS keychain/keyring integration; OAuth/IAM token refresh UI. |
| **Schema Explorer** | Collapsible tree: schemas → tables, views, columns (with PK/FK/type markers), indexes. Background refresh (`F5`). | Functions, triggers, enums, partitions, sequences; inline DDL editing; visual schema diff; ER diagrams. |
| **SQL Editor** | Multi-tab editor (`Terminal.Gui.Editor`) with PostgreSQL `.xshd` syntax highlighting, undo/redo, selection, clipboard, search/replace, and `$EDITOR` handoff. | Split editor panes; SQL formatter/linter; refactoring/rename; snippets library; saved query folders. |
| **Autocomplete** | Pure C# engine: keywords, schemas, tables, views, columns, aliases, CTEs, and FK-ranked `JOIN ... ON ...` snippets with auto-aliasing, naming-convention fallback, history boost, and fuzzy matching. | Correlated subquery inference; `jsonb` path completion; function signature help; `EXPLAIN`-backed type checking. |
| **Execution & Safety** | Run statement at caret or selection (`Ctrl+Enter` / `F9`); cancel running query (`Ctrl+K`); configurable row cap (default 500, DataGrip-style) with lazy `Ctrl+N` pagination; elapsed time & row count; per-profile `readOnly` enforcement; confirmation modal on destructive `UPDATE`/`DELETE` without `WHERE`, `TRUNCATE`, or `DROP`. | Inline cell editing; explicit transaction toolbar; query plan visualizer; multiple parallel result tabs per query. |
| **Results & Export** | Virtualized grid, client-side column sorting on fetched rows, distinct `NULL` rendering, toggleable vertical cell inspector (pretty-printed JSON/JSONB and long text). Streaming full-result-set export (all DB rows, not capped at 500) to CSV, XLSX, JSON, JSONL, and Markdown. | Parquet export; pinned columns. |
| **Headless CLI** | Shared profiles; `query`, `schema`, `profiles`, `history`, and `complete` commands; stdin piping; `--format table\|json\|jsonl\|csv\|markdown\|xlsx`; `--out` full-result streaming export; strict stdout/stderr separation. | MCP server wrapper; interactive REPL mode. |
| **Config & Telemetry** | Plain JSON under `~/.config/mydb/` (`%APPDATA%\mydb\` on Windows, override via `MYDB_CONFIG_DIR`); append-only `history.jsonl`; dark/light presets; zero telemetry. | Cloud sync; plugin system; custom user theme authoring. |

---

## 2. Solution Architecture & Tech Stack

The solution strictly separates the headless core from the TUI shell so `mydb-cli` stays lightweight and Native AOT-ready, and future frontends (e.g., an Avalonia desktop shell) can reuse every engine library unchanged.

```text
my-data-tui/
├── MyDb.sln
├── Directory.Build.props          # TargetFramework: net10.0, Nullable, TreatWarningsAsErrors
├── Directory.Packages.props       # Central Package Management
├── AGENTS.md                      # Canonical Terminal.Gui v2 & repository conventions
├── docs/
│   └── plan.md                    # This implementation plan
├── .github/
│   └── workflows/
│       ├── ci.yml                 # Build + test matrix (linux-x64, osx-arm64, win-x64)
│       └── release.yml            # Tag-triggered self-contained binaries + SHA-256 checksums
├── src/
│   ├── MyDb.Core/                 # Contracts, profiles, settings, JSONL history, exporters, SQL safety guard
│   ├── MyDb.Postgres/             # Npgsql 11 streaming execution, tab sessions, cancellation, pg_catalog queries
│   ├── MyDb.Schema/               # Immutable SchemaSnapshot graph (tables, columns, PKs, FKs, indexes) + cache
│   ├── MyDb.Completion/           # Pure C# error-tolerant PG lexer, splitter, scope tracker, FK JOIN ranker
│   ├── MyDb.Cli/                  # Headless executable (`mydb-cli`, System.CommandLine 3)
│   └── MyDb.Tui/                  # Interactive executable (`mydb`, Terminal.Gui v2 + Terminal.Gui.Editor)
└── tests/
    ├── MyDb.Core.Tests/           # Profiles, settings, history, safety classifier, exporters
    ├── MyDb.Completion.Tests/     # 50+ fixtures: incomplete SQL, CTEs, aliases, $$-quoting, FK JOIN ranking, perf
    ├── MyDb.Postgres.Tests/       # Real PostgreSQL integration tests (Testcontainers + xUnit) & unit tests
    └── MyDb.Tui.Tests/            # Headless view-model & state tests (tabs, sorting, cell inspector, completion)
```

### Target Framework & Dependencies

> **Note on SDK Alignment:** All core packages (`Npgsql 11.0.0`, `System.CommandLine 3.0.1`, `Terminal.Gui 2.6.0`, `Terminal.Gui.Editor 2.5.7`, `Testcontainers.PostgreSql 4.17.0`) ship native `net10.0` targets. We target `net10.0` (matching the installed .NET 10 SDK) with `LangVersion=latest`, `Nullable=enable`, and `TreatWarningsAsErrors=true`. Upgrading to `net11.0` when available is a one-line change in `Directory.Build.props`.

| Layer | Package | Version | Rationale |
|---|---|---|---|
| PostgreSQL driver | `Npgsql` | `11.0.0` | Native `net10.0`, AOT/trim-friendly, built-in `.pgpass` & `PG*` env support. |
| CLI framework | `System.CommandLine` | `3.0.1` | Reflection-free, Native AOT compatible, async `SetAction` handlers. |
| TUI toolkit | `Terminal.Gui` | `2.6.0` | Instance-based v2 (`Application.Create()`), `Pos`/`Dim` layout, `Scheme` theming, virtual `TableView`/`TreeView`. |
| SQL editor | `Terminal.Gui.Editor` | `2.5.7` | Rope-backed `TextDocument`, undo/redo, search/replace, clipboard, `.xshd` syntax highlighting. |
| Testing | `xunit`, `Testcontainers.PostgreSql` | `2.9.3` / `4.17.0` | Fast headless unit tests + real PostgreSQL container integration tests. |

---

## 3. Core Design Specifications

### 3.1 Configuration, Profiles & History (`~/.config/mydb/`)

- **`profiles.json`**: Human-editable, dotfile-safe connection profiles. Never persists plaintext passwords; loading a profile containing a plaintext `password` field logs a warning and rejects the plaintext field.
  - Password resolution precedence: explicit prompt/runtime override → `passwordEnv` env var → `PGPASSWORD` env var → `.pgpass` / `PGPASSFILE` (handled natively by Npgsql).
- **`settings.json`**: `defaultMaxRows` (500, matching DataGrip), `commandTimeoutSeconds` (30), `theme` (`"dark"` | `"light"`), `autoTriggerCompletion` (`true`), `inspectorVisible` (`false`).
- **`history.jsonl`**: Append-only JSON Lines (`timestamp`, `profile`, `database`, `sql`, `elapsedMs`, `rows`, `ok`, `error`). Easy to grep, zero native SQLite dependency.

### 3.2 Connection & Threading Model

- **Per-Tab Dedicated Connection (`PostgresTabSession`)**: Each TUI editor tab owns a dedicated `NpgsqlConnection` so `SET search_path`, temporary tables, and manual `BEGIN`/`COMMIT` transactions persist within that tab without bleeding into other tabs.
- **Pooled `NpgsqlDataSource`**: Used for background schema introspection and `mydb-cli` one-shot runs so schema refreshes never block active query tabs. Profiles can opt into `disablePooling` / `noResetOnClose` for PgBouncer compatibility.
- **Lock-Free `SchemaSnapshot`**: Introspection runs 3 bulk `pg_catalog` queries (`pg_class`+`pg_namespace`, `pg_attribute`+PKs, `pg_constraint` FKs+`pg_index`), builds an immutable `SchemaSnapshot` with precomputed inbound/outbound FK adjacency lists, and publishes it via atomic reference swap (`Volatile.Write`). `MyDb.Completion` reads snapshots with zero locks and zero DB round-trips.

### 3.3 Completion Engine (`MyDb.Completion`)

Pure C#, zero external binaries, sub-5 ms on a 200-table schema:

1. **`SqlLexer`**: Error-tolerant PostgreSQL tokenizer supporting single-quoted strings (`'...'`, `E'...'`), double-quoted identifiers (`"..."`), line comments (`--`), nested block comments (`/* /* */ */`), dollar-quoted bodies (`$$...$$`, `$tag$...$tag$`), `::` casts, numbers, punctuation, and identifiers/keywords with exact byte/char spans.
2. **`SqlStatementSplitter`**: Splits scripts on `;` strictly outside literals/comments/dollar-quoted blocks and extracts the statement containing any caret offset.
3. **`SqlScopeAnalyzer`**: Scans tokens up to and around the cursor to identify:
   - Active SQL clause (`Select`, `From`, `Join`, `On`, `Where`, `GroupBy`, `Having`, `OrderBy`, `Insert`, `Update`, `Delete`, `With`, `DotQualifier`, `Unknown`).
   - CTE definitions (`WITH cte(cols) AS (...)` or inferred `SELECT` projections).
   - All referenced tables/views/CTEs and their aliases (explicit `AS` or implicit).
4. **Ranked Candidate Engine**:
   - **After `JOIN`**:
     1. Explicit outbound & inbound FKs from tables currently in scope → full snippet `target_table alias ON alias.fk_col = src.pk_col` (handling multi-column composite FKs and auto-aliasing without collisions).
     2. Implicit naming heuristics (e.g., `customer_id` ↔ `customers.id` / `customer.id`) when explicit FKs are absent.
     3. Recently joined table pairs boosted from local `history.jsonl`.
     4. Remaining tables, views, and CTEs in the snapshot.
   - **After `ON`**: Explicit FK predicates between the joined table and prior tables in scope → naming-convention predicates → in-scope columns.
   - **After `qualifier.`**: Schema tables/views if `qualifier` is a schema, or columns of the referenced alias/table/CTE (with PK/FK/type annotations).
   - **Fuzzy Matching**: Prefix, word-boundary (`snake_case` initials like `oi` → `order_items`), and ordered subsequence (`em` → `email`) scoring.

### 3.4 Headless CLI Contract (`mydb-cli`)

Data writes strictly to `stdout`; timing, warnings, and errors write to `stderr`. Exit codes: `0` success, `1` general/SQL error, `2` invalid arguments/config, `3` write-protection blocked.

```bash
mydb-cli profiles list [--format table|json]
mydb-cli profiles validate

mydb-cli query -p prod-ro "SELECT id, email FROM users LIMIT 10" --format jsonl
cat report.sql | mydb-cli query -p local --format csv --out report.csv
cat report.sql | mydb-cli query -p local --format xlsx --out report.xlsx
mydb-cli query -p local "UPDATE users SET active = false WHERE id = 42" --allow-write

mydb-cli schema -p local [--schema public] [--table public.orders] --format json|table
mydb-cli complete -p local --sql "SELECT * FROM users u JOIN " --cursor 27 [--format json|table]
mydb-cli history [--profile local] [--search orders] [--limit 20] [--format table|json|jsonl]
```

### 3.5 Destructive Query Guardrails

`SqlSafetyClassifier` lexes the statement (ignoring comments and string literals) and classifies it as:
- `ReadOnly` (`SELECT`, `SHOW`, `EXPLAIN` without write CTEs, `VALUES`, `TABLE`)
- `Write` (`INSERT`, `UPDATE ... WHERE`, `DELETE ... WHERE`, `CREATE`, `ALTER`, etc.)
- `Destructive` (`UPDATE` without `WHERE`, `DELETE` without `WHERE`, `TRUNCATE`, `DROP`)

Enforcement:
- `readOnly` profiles block all `Write` and `Destructive` queries (and configure read-only session execution).
- `mydb-cli` blocks `Write`/`Destructive` queries unless `--allow-write` is passed (exit code 3).
- `mydb` TUI prompts with an explicit confirmation modal before running `Destructive` queries and blocks writes on `readOnly` profiles.

---

## 4. Phased Implementation Roadmap

### v0.1.0 — Completed Milestones (M0–M4)

| Phase | Milestone | Status | Verification |
|---|---|---|---|
| **M0** | Repository, Core & CI Skeleton | **Done** | `MyDb.Core` (`ProfileStore`, `SettingsStore`, `HistoryStore`, `SqlSafetyClassifier`, `ResultExporter`), 34 unit tests, CI matrix. |
| **M1** | Streaming Postgres & Headless CLI | **Done** | `MyDb.Postgres` (`PostgresQueryExecutor`, `PostgresTabSession`), `mydb-cli` (`profiles`, `query`, `history`), exit code `3` write guard, 5 Testcontainers PG 17 tests. |
| **M2** | Schema Graph & FK-Aware Completion | **Done** | `MyDb.Schema` (`SchemaSnapshot`, `SchemaCache`), `PostgresSchemaIntrospector` (3 bulk `pg_catalog` queries), `MyDb.Completion` (lexer, splitter, scope, FK `JOIN`/`ON` ranker), `mydb-cli schema` & `complete`, 72 fixtures + `< 5 ms` 200-table benchmark. |
| **M3** | TUI Shell, Editor & Results Grid | **Done** | `MyDb.Tui` (`mydb`) on `Terminal.Gui` v2.6 + `Terminal.Gui.Editor` 2.5.7, embedded `PostgreSql.xshd`, FK completion popover (`Ctrl+Space`), virtualized sortable grid (`F6`), vertical JSONB Cell Inspector (`F7`), destructive modal, 7 headless unit tests. |
| **M4** | Polish, Guardrails, Docs & Release CI | **Done** | `Ctrl+R` history search, `Ctrl+E` export dialog, `Ctrl+O` `$EDITOR` handoff, read-only/prod badges, `F8` dark/light toggle, `README.md` with live screenshots, tag-triggered `.github/workflows/release.yml`. |
| **M5** | Dogfooding Polish & Release Distribution | **Done** | `WorkspaceStore` (`workspace.json` tab/caret/pane/profile restore), Schema Explorer `/` live filter + `F10` quick actions & `CREATE TABLE` DDL summary (`DdlSummaryFormatter`), `Ctrl+Y`/`Ctrl+C` clipboard & Copy-as-`INSERT` (`ResultClipboardFormatter`), in-app Profile Manager + live `Test Connection`, verified 13 MB Native AOT `mydb-cli`, `dotnet tool` pack, and Homebrew formula template (`packaging/homebrew/mydb.rb`). |
| **M6** | Power Querying & Deep PostgreSQL | **Done** | Per-tab transaction state badge (`IDLE` / `IN TX` / `TX ABORTED`) with `Alt+C` Commit / `Alt+R` Rollback, collapsible `EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)` visualizer (`F11` / `Alt+E` + `mydb-cli explain`), lazy streaming pagination (`Ctrl+N` Fetch Next Page preserving sort), folder-backed Saved Queries (`~/.config/mydb/queries/*.sql`, `Ctrl+L`/`Ctrl+S`), and expanded `pg_catalog` introspection (functions/procedures, enums, sequences, triggers, partitioned tables). |
| **M7** | Completion v2 & Multi-Dialect Foundations (`v0.3.0`) | **Done** | Pluggable `IDatabaseProvider` / `ISchemaIntrospector` / `ITabSession` + `DatabaseProviderRegistry` in `MyDb.Core`, full `MyDb.Sqlite` dialect provider (`Microsoft.Data.Sqlite`: schema/FK/index/trigger/JSON introspection, `EXPLAIN QUERY PLAN`, transactions, streaming pagination/export, CLI & TUI profile support), Completion Engine v2 (derived tables `FROM (SELECT ...) sub`, correlated subqueries, `jsonb`/`json` path completion for `->`/`->>`/`#>`/`#>>` & `json_extract`, built-in & schema function signature help), and optional `postgres-language-server` LSP JSON-RPC bridge (`mydb-cli lint` + live TUI diagnostics). |

> **Total verified**: 162/162 headless unit & SQLite tests + 9/9 live PostgreSQL 17 integration tests passing with 0 warnings; `mydb-cli` Native AOT publish verified.

---

## 5. What's Next — Post-v0.3.0 Roadmap (M8)

### Phase 7 (M7 — v0.3.0): Completion v2 & Multi-Dialect Foundations *(Completed)*
- [x] **Provider abstraction**: Extract `IDatabaseProvider`, `ISchemaIntrospector`, `ITabSession`, and `DatabaseProviderRegistry` into `MyDb.Core` so `MyDb.Postgres` becomes one pluggable provider.
- [x] **Second dialect (`MyDb.Sqlite`)**: Added `MyDb.Sqlite` (`Microsoft.Data.Sqlite`) reusing the entire schema graph, completion engine, TUI, and CLI (SQL Server `MyDb.SqlServer` remains an easy future provider on the same interface).
- [x] **Completion Engine v2**:
  - Derived-table (`FROM (SELECT ...) sub`) and correlated subquery column inference.
  - `jsonb`/`json` key/path completion (`->`, `->>`, `#>`, `#>>`, `json_extract`) from sampled or typed schemas and live observed query results.
  - Built-in PostgreSQL & SQLite function catalog with live signature help & return-type hints (`SqlCompletionEngine.GetSignatureHelp`, `mydb-cli complete --signature`, TUI status bar hints).
  - Optional `postgres-language-server` JSON-RPC bridge (`PostgresLanguageServerClient`, `mydb-cli lint`, optional live TUI diagnostics).

### Phase 8 (M8 — v0.4.0): Connectivity, Safe Editing & Agent Ecosystem *(Recommended Next)*
- [ ] **Built-in SSH tunneling**: Optional bastion/jump-host port forwarding configured directly in `profiles.json`.
- [ ] **MCP server mode (`mydb-cli mcp`)**: Expose read-only `query` and `schema` tools over stdio MCP for AI coding agents using the same profiles and write-protection guardrails.
- [ ] **Safe PK-backed inline cell editing**: Edit cells in the results grid with a staged diff preview modal showing the exact `UPDATE ... WHERE pk = ...` SQL before committing.
- [ ] **Optional Desktop GUI (`MyDb.Desktop`)**: Thin Avalonia UI shell over the existing headless libraries only if TUI constraints become a bottleneck.

---

## 6. Key Architectural Risks & Mitigations

1. **PostgreSQL syntax highlighting in `Terminal.Gui.Editor`**: Shipped embedded `PostgreSql.xshd` (with escaped `\#` for `IgnorePatternWhitespace` and regression test in `MyDb.Tui.Tests`).
2. **Native AOT pragmatism**: `MyDb.Core`, `MyDb.Schema`, `MyDb.Completion`, `MyDb.Postgres`, and `MyDb.Cli` use source-generated `System.Text.Json` contexts (`IsAotCompatible=true`). `MyDb.Tui` ships as a self-contained single-file binary in v0.1.
3. **PostgreSQL statement splitting**: `SqlLexer` + `SqlStatementSplitter` handle `$$ ... $$` / `$tag$ ... $tag$` dollar-quoting, escaped quotes, and nested `/* ... */` comments so `Ctrl+Enter`/`F9` always runs the exact statement at caret.
4. **Terminal keybinding portability**: Avoid terminal-colliding combos (e.g., `Ctrl+I` == `Tab`, hence `F7` for Cell Inspector) and keep all xUnit suites headless with `async Task` + `CancellationToken` timeouts.
