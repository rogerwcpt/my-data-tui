# my-data-cli (`mydb-cli`)

A fast, headless multi-dialect SQL CLI (`mydb-cli`) for **PostgreSQL** and **SQLite** sharing profiles, settings, and history with the `mydb` TUI. Features strict `stdout`/`stderr` separation, write-protection guardrails (exit code `3`), O(1)-memory streaming CSV/Excel (`.xlsx`)/JSON/JSONL/Markdown export, `EXPLAIN` plans, schema introspection, FK-aware completion, and optional `postgres-language-server` linting.

## Install and run

Requires the **.NET 10 SDK** and **Apple silicon macOS, Linux x64, or Windows x64**.

```sh
dotnet tool install --global my-data-cli
mydb-cli --help
```

Ensure `~/.dotnet/tools` is on your `PATH` (on Windows, the .NET SDK adds `%USERPROFILE%\.dotnet\tools` automatically).

For the interactive TUI (`my-data-tui`), install `my-data-tui`:

```sh
dotnet tool install --global my-data-tui
my-data-tui
```

## Quick start

```sh
# List configured profiles (~/.config/mydb/profiles.json)
mydb-cli profiles list

# Query and pipe JSONL to jq (data on stdout, timing on stderr)
mydb-cli query -p local "SELECT id, email FROM users LIMIT 10" --format jsonl | jq .

# Stream full database result set to Excel (.xlsx) or CSV
mydb-cli query -p local --out report.xlsx "SELECT * FROM orders"

# Inspect execution plans and schema metadata
mydb-cli explain -p local "SELECT * FROM orders" --analyze
mydb-cli schema -p local --format table
```

## Update

```sh
dotnet tool update --global my-data-cli
```

See the [full documentation](https://github.com/rogerwcpt/weissdigital-my-data-tui/blob/main/README.md) for all commands, profiles, and exit codes. Report bugs or request features in [GitHub Issues](https://github.com/rogerwcpt/weissdigital-my-data-tui/issues).
