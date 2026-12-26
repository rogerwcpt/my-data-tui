# Repository & Terminal.Gui v2 Conventions

## Architecture Rules
- Keep `MyDb.Core`, `MyDb.Schema`, `MyDb.Completion`, and `MyDb.Postgres` strictly free of any UI (`Terminal.Gui`) dependencies.
- Use source-generated `System.Text.Json` contexts (`MyDbJsonContext`) for all config, profile, history, and CLI JSON serialization so `MyDb.Cli` stays Native AOT-ready.
- Never write plaintext passwords to `profiles.json` or logs. Reject/warn if a profile contains a plaintext `password` field.
- Separate CLI `stdout` (query/schema/completion data only) from `stderr` (timing, warnings, errors).
- Exit code `3` is reserved for write-protection violations (`readOnly` profile or missing `--allow-write`).

## Terminal.Gui v2 Conventions (v2.6+)
- **Always use instance-based application lifecycle**: `using IApplication app = Application.Create(); app.Init(); ... app.Run(window);` — NEVER use obsolete v1 static `Application.Init()` / `Application.Run()` / `Application.Top` patterns.
- Use `Window` or `Runnable` as top-level views and `Dialog` for modals.
- Use `Pos` and `Dim` for all layout (`Dim.Fill()`, `Dim.Percent(...)`, `Pos.Right(...)`, `Pos.Bottom(...)`).
- Use `Scheme` / `ThemeManager` for theming rather than legacy `ColorScheme`.
- Use `app.Invoke(() => ...)` to marshal async background results (query execution, schema refresh) back onto the UI thread.
- Keep unit tests headless: never require an attached TTY or PTY in `dotnet test`.
- Prefer `async Task` tests with `CancellationToken` timeouts over synchronous `.Wait()` or `Thread.Sleep()`.
