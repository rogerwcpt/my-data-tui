# my-data-tui

A fast, open-source .NET terminal database client (`my-data-tui`) for **PostgreSQL** and **SQLite**, featuring lock-free foreign-key-aware `JOIN ... ON ...` autocompletion, derived-table & `jsonb` path intelligence, vertical JSONB inspection, `EXPLAIN` plan visualization, and O(1)-memory streaming CSV/Excel (`.xlsx`) export.

## Install and run

Requires the **.NET 10 SDK** and **Apple silicon macOS, Linux x64, or Windows x64**.

```sh
dotnet tool install --global my-data-tui
my-data-tui
```

Ensure `~/.dotnet/tools` is on your `PATH` (on Windows, the .NET SDK adds `%USERPROFILE%\.dotnet\tools` automatically).

For the companion headless CLI (`mydb-cli`), install `my-data-cli`:

```sh
dotnet tool install --global my-data-cli
mydb-cli --help
```

## Quick start

1. Run `my-data-tui` (or `my-data-tui -p <profile>`).
2. Press **Ctrl+P** to open the Profile Manager and add a PostgreSQL or SQLite profile (or use **Quick Connect** with SQLite `:memory:` to try it without a database server).
3. Press **Ctrl+Space** for FK-aware `JOIN`, column, `jsonb`, and function completion.
4. Press **F9** (or **Ctrl+Enter**) to run the statement at the caret.

| Key | Action |
| --- | --- |
| `F9` / `Ctrl+Enter` | Execute selected SQL or statement at caret |
| `Ctrl+Space` | FK-aware `JOIN`, column, `jsonb`, and function completion |
| `Ctrl+P` | Profile Manager & Quick Connect (PostgreSQL & SQLite) |
| `F7` | Toggle vertical Cell & JSONB Inspector |
| `F11` / `Alt+E` | `EXPLAIN` / `EXPLAIN (ANALYZE, BUFFERS)` Visualizer |
| `Ctrl+E` | Stream-export full result set to CSV, Excel (`.xlsx`), JSON, JSONL, or Markdown |
| `Ctrl+Q` | Quit and persist open workspace tabs |

Configuration is stored in `~/.config/mydb/` (`%APPDATA%\mydb\` on Windows) and shared with `mydb-cli`.

## Update

```sh
dotnet tool update --global my-data-tui
```

See the [full documentation](https://github.com/rogerwcpt/weissdigital-my-data-tui/blob/main/README.md) for all keybindings, configuration, and architecture. Report bugs or request features in [GitHub Issues](https://github.com/rogerwcpt/weissdigital-my-data-tui/issues).
