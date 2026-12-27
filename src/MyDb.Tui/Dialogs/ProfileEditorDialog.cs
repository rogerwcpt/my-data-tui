using System.Globalization;
using MyDb.Core.Config;
using MyDb.Core.Models;
using MyDb.Postgres;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace MyDb.Tui.Dialogs;

public sealed record ProfileEditOutcome(
    ConnectionProfile Profile,
    bool MakeDefault);

/// <summary>
/// Modal dialog to add or edit a ConnectionProfile (never storing plaintext passwords)
/// with a built-in async Test Connection check.
/// </summary>
public static class ProfileEditorDialog
{
    public static ProfileEditOutcome? Show(
        IApplication app,
        ConnectionProfile? existing,
        bool isCurrentlyDefault,
        PostgresQueryExecutor testExecutor)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(testExecutor);

        ProfileEditOutcome? outcome = null;

        Dialog dialog = new()
        {
            Title = existing is null ? "Add PostgreSQL Profile" : $"Edit Profile — {existing.Name}",
            Width = 74,
            Height = 23,
        };

        Label nameLbl = new() { Text = "Name:", X = 1, Y = 1 };
        TextField nameField = new() { Text = existing?.Name ?? "dev", X = 16, Y = 1, Width = 24 };

        Label badgeLbl = new() { Text = "Badge:", X = 42, Y = 1 };
        TextField badgeField = new() { Text = existing?.BadgeColor ?? "green", X = 49, Y = 1, Width = 14 };

        Label hostLbl = new() { Text = "Host:", X = 1, Y = 3 };
        TextField hostField = new() { Text = existing?.Host ?? "127.0.0.1", X = 16, Y = 3, Width = 24 };

        Label portLbl = new() { Text = "Port:", X = 42, Y = 3 };
        TextField portField = new()
        {
            Text = (existing?.Port ?? 5432).ToString(CultureInfo.InvariantCulture),
            X = 49,
            Y = 3,
            Width = 8,
        };

        Label dbLbl = new() { Text = "Database:", X = 1, Y = 5 };
        TextField dbField = new() { Text = existing?.Database ?? "postgres", X = 16, Y = 5, Width = 24 };

        Label userLbl = new() { Text = "Username:", X = 42, Y = 5 };
        TextField userField = new() { Text = existing?.Username ?? "postgres", X = 52, Y = 5, Width = 18 };

        Label sslLbl = new() { Text = "SSL Mode:", X = 1, Y = 7 };
        TextField sslField = new() { Text = existing?.SslMode ?? "Prefer", X = 16, Y = 7, Width = 18 };

        Label pwEnvLbl = new() { Text = "Password Env:", X = 1, Y = 9 };
        TextField pwEnvField = new() { Text = existing?.PasswordEnv ?? string.Empty, X = 16, Y = 9, Width = 30 };

        Label pwNote = new()
        {
            Text = "(Env var name or leave blank for ~/.pgpass — plaintext passwords are never saved)",
            X = 1,
            Y = 10,
            Width = Dim.Fill(1),
        };

        Label passfileLbl = new() { Text = "Passfile:", X = 1, Y = 12 };
        TextField passfileField = new() { Text = existing?.Passfile ?? string.Empty, X = 16, Y = 12, Width = Dim.Fill(1) };

        CheckBox readOnlyCheck = new()
        {
            Text = "Read-Only Profile",
            X = 1,
            Y = 14,
            Value = existing?.ReadOnly == true ? CheckState.Checked : CheckState.UnChecked,
        };

        CheckBox defaultCheck = new()
        {
            Text = "Default Profile",
            X = 24,
            Y = 14,
            Value = isCurrentlyDefault ? CheckState.Checked : CheckState.UnChecked,
        };

        CheckBox pgbouncerCheck = new()
        {
            Text = "PgBouncer (Disable Pooling)",
            X = 44,
            Y = 14,
            Value = existing?.DisablePooling == true ? CheckState.Checked : CheckState.UnChecked,
        };

        Label statusLabel = new()
        {
            Text = "Ready — press Test Connection to verify connectivity.",
            X = 1,
            Y = 16,
            Width = Dim.Fill(1),
            Height = 2,
        };

        (ConnectionProfile? Profile, string? Error) BuildCandidate()
        {
            string name = nameField.Text?.Trim() ?? string.Empty;
            string host = hostField.Text?.Trim() ?? string.Empty;
            string db = dbField.Text?.Trim() ?? string.Empty;
            string user = userField.Text?.Trim() ?? string.Empty;

            if (string.IsNullOrWhiteSpace(name))
            {
                return (null, "Profile name is required.");
            }

            if (string.IsNullOrWhiteSpace(host))
            {
                return (null, "Host is required.");
            }

            if (!int.TryParse(portField.Text?.Trim(), CultureInfo.InvariantCulture, out int port) || port is <= 0 or > 65535)
            {
                return (null, "Port must be between 1 and 65535.");
            }

            if (string.IsNullOrWhiteSpace(db))
            {
                return (null, "Database is required.");
            }

            if (string.IsNullOrWhiteSpace(user))
            {
                return (null, "Username is required.");
            }

            string? ssl = string.IsNullOrWhiteSpace(sslField.Text) ? null : sslField.Text.Trim();
            string? pwEnv = string.IsNullOrWhiteSpace(pwEnvField.Text) ? null : pwEnvField.Text.Trim();
            string? passfile = string.IsNullOrWhiteSpace(passfileField.Text) ? null : passfileField.Text.Trim();
            string? badge = string.IsNullOrWhiteSpace(badgeField.Text) ? null : badgeField.Text.Trim();

            ConnectionProfile built = new()
            {
                Name = name,
                Host = host,
                Port = port,
                Database = db,
                Username = user,
                SslMode = ssl,
                PasswordEnv = pwEnv,
                Passfile = passfile,
                BadgeColor = badge,
                ReadOnly = readOnlyCheck.Value == CheckState.Checked,
                DisablePooling = pgbouncerCheck.Value == CheckState.Checked,
                NoResetOnClose = pgbouncerCheck.Value == CheckState.Checked,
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

            string? pwOverride = ProfileStore.ResolvePassword(candidate) is null
                ? PasswordPromptDialog.Show(app, candidate)
                : null;

            statusLabel.Text = $"Testing {candidate.Username}@{candidate.Host}:{candidate.Port}/{candidate.Database}...";
            statusLabel.SetNeedsDraw();

            _ = Task.Run(async () =>
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
                try
                {
                    QueryResult res = await testExecutor.ExecuteAsync(
                        candidate,
                        "SELECT version()",
                        new QueryExecutionOptions(MaxRows: 1, CommandTimeoutSeconds: 10, ReadOnly: true),
                        passwordOverride: pwOverride,
                        cancellationToken: cts.Token).ConfigureAwait(false);

                    string ver = res.Rows.Count > 0 ? (res.Rows[0][0] ?? "PostgreSQL") : "PostgreSQL";
                    if (ver.Length > 60)
                    {
                        ver = ver[..59] + "…";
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

            outcome = new ProfileEditOutcome(candidate, defaultCheck.Value == CheckState.Checked);
            app.RequestStop(dialog);
        };

        Button cancelBtn = new() { Text = "_Cancel" };
        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(
            nameLbl, nameField, badgeLbl, badgeField,
            hostLbl, hostField, portLbl, portField,
            dbLbl, dbField, userLbl, userField,
            sslLbl, sslField,
            pwEnvLbl, pwEnvField, pwNote,
            passfileLbl, passfileField,
            readOnlyCheck, defaultCheck, pgbouncerCheck,
            statusLabel);
        dialog.AddButton(testBtn);
        dialog.AddButton(saveBtn);
        dialog.AddButton(cancelBtn);

        app.Run(dialog);
        dialog.Dispose();

        return outcome;
    }
}
