using System.Globalization;
using MyDb.Core.Config;
using MyDb.Core.Models;
using MyDb.Core.Providers;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace MyDb.Tui.Dialogs;

public sealed record ProfileEditOutcome(
    ConnectionProfile Profile,
    bool MakeDefault,
    string? SessionPassword = null);

/// <summary>
/// Modal dialog to add or edit a PostgreSQL or SQLite ConnectionProfile with live Test Connection,
/// optional ~/.pgpass persistence (0600), and an Advanced modal for SSL/env/passfile/PgBouncer settings.
/// </summary>
public static class ProfileEditorDialog
{
    private sealed class AdvancedProfileOptions
    {
        public string? SslMode { get; set; }
        public string? BadgeColor { get; set; }
        public string? PasswordEnv { get; set; }
        public string? Passfile { get; set; }
        public bool DisablePooling { get; set; }
    }

    public static ProfileEditOutcome? Show(
        IApplication app,
        ConnectionProfile? existing,
        bool isCurrentlyDefault,
        DatabaseProviderRegistry providers,
        string? initialPassword = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(providers);

        ProfileEditOutcome? outcome = null;

        AdvancedProfileOptions advanced = new()
        {
            SslMode = existing?.SslMode ?? "Prefer",
            BadgeColor = existing?.BadgeColor ?? "green",
            PasswordEnv = existing?.PasswordEnv,
            Passfile = existing?.Passfile,
            DisablePooling = existing?.DisablePooling == true,
        };

        bool isSqliteInitial = existing?.Dialect == DatabaseDialect.Sqlite;
        bool hasSavedPassword = existing is not null && !isSqliteInitial &&
            (ProfileStore.ResolvePassword(existing) is not null || PgPassStore.HasEntry(existing));

        Dialog dialog = new()
        {
            Title = existing is null ? "Add Database Profile" : $"Edit Profile — {existing.Name}",
            Width = 76,
            Height = 20,
        };

        Label nameLbl = new() { Text = "Name:", X = 1, Y = 1 };
        TextField nameField = DialogStyles.StyleInput(new TextField
        {
            Text = existing?.Name ?? "dev",
            X = 12,
            Y = 1,
            Width = 24,
        });

        CheckBox sqliteCheck = new()
        {
            Text = "SQLite (file / :memory:)",
            X = 39,
            Y = 1,
            Value = isSqliteInitial ? CheckState.Checked : CheckState.UnChecked,
        };

        Label dbLbl = new() { Text = isSqliteInitial ? "File/Path:" : "Database:", X = 1, Y = 3 };
        TextField dbField = DialogStyles.StyleInput(new TextField
        {
            Text = existing?.Database ?? "postgres",
            X = 12,
            Y = 3,
            Width = 24,
        });

        Label hostLbl = new() { Text = "Host:", X = 39, Y = 3 };
        TextField hostField = DialogStyles.StyleInput(new TextField
        {
            Text = existing?.Host ?? "127.0.0.1",
            X = 46,
            Y = 3,
            Width = 26,
        });

        Label userLbl = new() { Text = "Username:", X = 1, Y = 5 };
        TextField userField = DialogStyles.StyleInput(new TextField
        {
            Text = existing?.Username ?? "postgres",
            X = 12,
            Y = 5,
            Width = 24,
        });

        Label portLbl = new() { Text = "Port:", X = 39, Y = 5 };
        TextField portField = DialogStyles.StyleInput(new TextField
        {
            Text = (existing?.Port ?? 5432).ToString(CultureInfo.InvariantCulture),
            X = 46,
            Y = 5,
            Width = 8,
        });

        Label pwLbl = new() { Text = "Password:", X = 1, Y = 7 };
        TextField pwField = DialogStyles.StyleInput(new TextField
        {
            Text = initialPassword ?? string.Empty,
            X = 12,
            Y = 7,
            Width = 48,
            Secret = true,
        });

        CheckBox showPwCheck = new()
        {
            Text = "Show",
            X = 62,
            Y = 7,
            Value = CheckState.UnChecked,
        };
        showPwCheck.ValueChanged += (_, _) =>
        {
            pwField.Secret = showPwCheck.Value != CheckState.Checked;
            pwField.SetNeedsDraw();
        };

        CheckBox rememberCheck = new()
        {
            Text = "Remember in ~/.pgpass (0600, never saved in profiles.json)",
            X = 12,
            Y = 8,
            Value = CheckState.Checked,
        };

        CheckBox readOnlyCheck = new()
        {
            Text = "Read-Only",
            X = 1,
            Y = 10,
            Value = existing?.ReadOnly == true ? CheckState.Checked : CheckState.UnChecked,
        };

        CheckBox defaultCheck = new()
        {
            Text = "Default Profile",
            X = 18,
            Y = 10,
            Value = isCurrentlyDefault ? CheckState.Checked : CheckState.UnChecked,
        };

        Button advancedBtn = new()
        {
            Text = "Ad_vanced...",
            X = 42,
            Y = 10,
        };
        advancedBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            ShowAdvancedDialog(app, advanced);
        };

        void SyncDialectFields()
        {
            bool isSqlite = sqliteCheck.Value == CheckState.Checked;
            dbLbl.Text = isSqlite ? "File/Path:" : "Database:";
            hostField.Enabled = !isSqlite;
            portField.Enabled = !isSqlite;
            userField.Enabled = !isSqlite;
            pwField.Enabled = !isSqlite;
            showPwCheck.Enabled = !isSqlite;
            rememberCheck.Enabled = !isSqlite;
            if (isSqlite && string.Equals(dbField.Text?.Trim(), "postgres", StringComparison.OrdinalIgnoreCase))
            {
                dbField.Text = ":memory:";
            }

            dialog.SetNeedsDraw();
        }

        sqliteCheck.ValueChanged += (_, _) => SyncDialectFields();
        SyncDialectFields();

        Label statusLabel = new()
        {
            Text = isSqliteInitial
                ? "SQLite profile: enter a .db file path or :memory:, then Test Connection or Save."
                : (hasSavedPassword
                    ? "Password already configured (env/~/.pgpass). Leave Password blank to keep it."
                    : "Enter connection details, then press Test Connection or Save."),
            X = 1,
            Y = 12,
            Width = Dim.Fill(1),
            Height = 2,
        };

        (ConnectionProfile? Profile, string? Error) BuildCandidate()
        {
            bool isSqlite = sqliteCheck.Value == CheckState.Checked;
            string name = nameField.Text?.Trim() ?? string.Empty;
            string db = dbField.Text?.Trim() ?? string.Empty;

            if (string.IsNullOrWhiteSpace(name))
            {
                return (null, "Profile name is required.");
            }

            if (string.IsNullOrWhiteSpace(db))
            {
                return (null, isSqlite ? "SQLite file path (or :memory:) is required." : "Database is required.");
            }

            if (isSqlite)
            {
                ConnectionProfile sqliteBuilt = new()
                {
                    Name = name,
                    Dialect = DatabaseDialect.Sqlite,
                    Database = db,
                    BadgeColor = string.IsNullOrWhiteSpace(advanced.BadgeColor) ? null : advanced.BadgeColor.Trim(),
                    ReadOnly = readOnlyCheck.Value == CheckState.Checked,
                    DisablePooling = advanced.DisablePooling,
                };

                return (sqliteBuilt, null);
            }

            string host = hostField.Text?.Trim() ?? string.Empty;
            string user = userField.Text?.Trim() ?? string.Empty;

            if (string.IsNullOrWhiteSpace(host))
            {
                return (null, "Host is required.");
            }

            if (!int.TryParse(portField.Text?.Trim(), CultureInfo.InvariantCulture, out int port) || port is <= 0 or > 65535)
            {
                return (null, "Port must be between 1 and 65535.");
            }

            if (string.IsNullOrWhiteSpace(user))
            {
                return (null, "Username is required.");
            }

            ConnectionProfile built = new()
            {
                Name = name,
                Dialect = DatabaseDialect.Postgres,
                Host = host,
                Port = port,
                Database = db,
                Username = user,
                SslMode = string.IsNullOrWhiteSpace(advanced.SslMode) ? null : advanced.SslMode.Trim(),
                PasswordEnv = string.IsNullOrWhiteSpace(advanced.PasswordEnv) ? null : advanced.PasswordEnv.Trim(),
                Passfile = string.IsNullOrWhiteSpace(advanced.Passfile) ? null : advanced.Passfile.Trim(),
                BadgeColor = string.IsNullOrWhiteSpace(advanced.BadgeColor) ? null : advanced.BadgeColor.Trim(),
                ReadOnly = readOnlyCheck.Value == CheckState.Checked,
                DisablePooling = advanced.DisablePooling,
                NoResetOnClose = advanced.DisablePooling,
            };

            return (built, null);
        }

        Button testBtn = new() { Text = "_Test Connection" };
        testBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            (ConnectionProfile? candidate, string? error) = BuildCandidate();
            if (candidate is null)
            {
                statusLabel.Text = $"Validation error: {error}";
                statusLabel.SetNeedsDraw();
                return;
            }

            IDatabaseProvider provider = providers.GetProvider(candidate);
            string? pwOverride = provider.RequiresPassword && !string.IsNullOrEmpty(pwField.Text) ? pwField.Text : null;

            statusLabel.Text = candidate.Dialect == DatabaseDialect.Sqlite
                ? $"Testing SQLite {candidate.Database}..."
                : $"Testing {candidate.Username}@{candidate.Host}:{candidate.Port}/{candidate.Database}...";
            statusLabel.SetNeedsDraw();

            _ = Task.Run(async () =>
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
                try
                {
                    QueryResult res = await provider.Executor.ExecuteAsync(
                        candidate,
                        provider.VersionQuery,
                        new QueryExecutionOptions(MaxRows: 1, CommandTimeoutSeconds: 10, ReadOnly: true),
                        passwordOverride: pwOverride,
                        cancellationToken: cts.Token).ConfigureAwait(false);

                    string ver = res.Rows.Count > 0 ? (res.Rows[0][0] ?? provider.DisplayName) : provider.DisplayName;
                    if (ver.Length > 58)
                    {
                        ver = ver[..57] + "…";
                    }

                    app.Invoke(() =>
                    {
                        statusLabel.Text = $"OK ({res.ElapsedMs} ms): {ver}";
                        statusLabel.SetNeedsDraw();
                    });
                }
                catch (Exception ex)
                {
                    app.Invoke(() =>
                    {
                        statusLabel.Text = $"Connection failed: {ex.Message}";
                        statusLabel.SetNeedsDraw();
                    });
                }
            });
        };

        Button saveBtn = new() { Text = "_Save", IsDefault = true };
        saveBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            (ConnectionProfile? candidate, string? error) = BuildCandidate();
            if (candidate is null)
            {
                statusLabel.Text = $"Validation error: {error}";
                statusLabel.SetNeedsDraw();
                return;
            }

            string? enteredPassword = candidate.Dialect == DatabaseDialect.Postgres && !string.IsNullOrEmpty(pwField.Text)
                ? pwField.Text
                : null;
            if (enteredPassword is not null && rememberCheck.Value == CheckState.Checked)
            {
                try
                {
                    PgPassStore.Upsert(candidate, enteredPassword);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    statusLabel.Text = $"Could not write ~/.pgpass ({ex.Message}). Uncheck Remember to keep in-memory.";
                    statusLabel.SetNeedsDraw();
                    return;
                }
            }

            outcome = new ProfileEditOutcome(
                candidate,
                defaultCheck.Value == CheckState.Checked,
                enteredPassword);
            app.RequestStop(dialog);
        };

        Button cancelBtn = new() { Text = "_Cancel" };
        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(
            nameLbl, nameField, sqliteCheck,
            dbLbl, dbField, hostLbl, hostField,
            userLbl, userField, portLbl, portField,
            pwLbl, pwField, showPwCheck, rememberCheck,
            readOnlyCheck, defaultCheck, advancedBtn,
            statusLabel);
        dialog.AddButton(testBtn);
        dialog.AddButton(saveBtn);
        dialog.AddButton(cancelBtn);

        DialogStyles.FocusOnOpen(dialog, existing is null ? nameField : (isSqliteInitial ? dbField : pwField));

        app.Run(dialog);
        dialog.Dispose();

        return outcome;
    }

    private static void ShowAdvancedDialog(IApplication app, AdvancedProfileOptions options)
    {
        Dialog dialog = new()
        {
            Title = "Advanced Profile Settings",
            Width = 66,
            Height = 15,
        };

        Label sslLbl = new() { Text = "SSL Mode:", X = 1, Y = 1 };
        TextField sslField = DialogStyles.StyleInput(new TextField
        {
            Text = options.SslMode ?? "Prefer",
            X = 16,
            Y = 1,
            Width = 18,
        });

        Label badgeLbl = new() { Text = "Badge:", X = 38, Y = 1 };
        TextField badgeField = DialogStyles.StyleInput(new TextField
        {
            Text = options.BadgeColor ?? "green",
            X = 46,
            Y = 1,
            Width = 14,
        });

        Label pwEnvLbl = new() { Text = "Password Env:", X = 1, Y = 3 };
        TextField pwEnvField = DialogStyles.StyleInput(new TextField
        {
            Text = options.PasswordEnv ?? string.Empty,
            X = 16,
            Y = 3,
            Width = Dim.Fill(1),
        });

        Label passfileLbl = new() { Text = "Passfile:", X = 1, Y = 5 };
        TextField passfileField = DialogStyles.StyleInput(new TextField
        {
            Text = options.Passfile ?? string.Empty,
            X = 16,
            Y = 5,
            Width = Dim.Fill(1),
        });

        CheckBox pgbouncerCheck = new()
        {
            Text = "PgBouncer (Disable Pooling & No Reset On Close)",
            X = 1,
            Y = 7,
            Value = options.DisablePooling ? CheckState.Checked : CheckState.UnChecked,
        };

        Label hintLbl = new()
        {
            Text = "SSL Modes: Disable, Allow, Prefer, Require, VerifyCA, VerifyFull",
            X = 1,
            Y = 9,
            Width = Dim.Fill(1),
        };

        Button okBtn = new() { Text = "_Done", IsDefault = true };
        okBtn.Accepting += (_, args) =>
        {
            options.SslMode = string.IsNullOrWhiteSpace(sslField.Text) ? null : sslField.Text.Trim();
            options.BadgeColor = string.IsNullOrWhiteSpace(badgeField.Text) ? null : badgeField.Text.Trim();
            options.PasswordEnv = string.IsNullOrWhiteSpace(pwEnvField.Text) ? null : pwEnvField.Text.Trim();
            options.Passfile = string.IsNullOrWhiteSpace(passfileField.Text) ? null : passfileField.Text.Trim();
            options.DisablePooling = pgbouncerCheck.Value == CheckState.Checked;
            args.Handled = true;
            app.RequestStop(dialog);
        };

        Button cancelBtn = new() { Text = "_Cancel" };
        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(
            sslLbl, sslField, badgeLbl, badgeField,
            pwEnvLbl, pwEnvField,
            passfileLbl, passfileField,
            pgbouncerCheck, hintLbl);
        dialog.AddButton(okBtn);
        dialog.AddButton(cancelBtn);

        DialogStyles.FocusOnOpen(dialog, sslField);

        app.Run(dialog);
        dialog.Dispose();
    }
}
