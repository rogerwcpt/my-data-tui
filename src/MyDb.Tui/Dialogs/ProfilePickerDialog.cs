using System.Collections.ObjectModel;
using System.Globalization;
using MyDb.Core.Config;
using MyDb.Core.Models;
using MyDb.Core.Providers;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace MyDb.Tui.Dialogs;

public sealed record ProfilePickerOutcome(
    ConnectionProfile? SelectedProfile,
    ProfilesConfig UpdatedConfig,
    string? PasswordOverride = null);

public static class ProfilePickerDialog
{
    public static ProfilePickerOutcome Show(
        IApplication app,
        ProfileStore profileStore,
        ProfilesConfig initialConfig,
        DatabaseProviderRegistry providers,
        IReadOnlyDictionary<string, string>? sessionPasswords = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(profileStore);
        ArgumentNullException.ThrowIfNull(initialConfig);
        ArgumentNullException.ThrowIfNull(providers);

        List<ConnectionProfile> workingProfiles = [.. initialConfig.Profiles];
        string? defaultProfile = initialConfig.DefaultProfile;
        Dictionary<string, string> workingPasswords = sessionPasswords is not null
            ? new Dictionary<string, string>(sessionPasswords, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        ConnectionProfile? selected = null;
        bool useQuickConnect = false;

        Dialog dialog = new()
        {
            Title = "Database Profiles & Connection Manager (Ctrl+P)",
            Width = 86,
            Height = 23,
        };

        ObservableCollection<string> labels = [];

        Label listLabel = new()
        {
            Text = $"Profiles ({profileStore.ProfilesPath}):",
            X = 1,
            Y = 0,
            Width = Dim.Fill(1),
        };

        ListView listView = new()
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Height = 6,
        };
        listView.SetSource(labels);

        void RebuildLabels(int selectIndex = 0)
        {
            labels.Clear();
            foreach (ConnectionProfile p in workingProfiles)
            {
                string ro = p.ReadOnly ? "[RO]" : "[RW]";
                string def = p.Name.Equals(defaultProfile, StringComparison.OrdinalIgnoreCase) ? "*" : " ";
                string target = p.Dialect == DatabaseDialect.Sqlite
                    ? $"[SQLite] {p.Database}"
                    : $"[PG] {p.Username}@{p.Host}:{p.Port}/{p.Database}";
                labels.Add($"{def} {p.Name,-16} {target} {ro}");
            }

            if (labels.Count > 0)
            {
                listView.SelectedItem = Math.Clamp(selectIndex, 0, labels.Count - 1);
            }
        }

        void PersistProfiles()
        {
            profileStore.Save(new ProfilesConfig
            {
                DefaultProfile = defaultProfile,
                Profiles = workingProfiles,
            });
        }

        RebuildLabels();

        Button addBtn = new() { Text = "_Add", X = 1, Y = 8 };
        addBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            ProfileEditOutcome? created = ProfileEditorDialog.Show(app, existing: null, isCurrentlyDefault: workingProfiles.Count == 0, providers);
            if (created is not null)
            {
                int existingIdx = workingProfiles.FindIndex(p => p.Name.Equals(created.Profile.Name, StringComparison.OrdinalIgnoreCase));
                if (existingIdx >= 0)
                {
                    workingProfiles[existingIdx] = created.Profile;
                }
                else
                {
                    workingProfiles.Add(created.Profile);
                    existingIdx = workingProfiles.Count - 1;
                }

                if (created.MakeDefault)
                {
                    defaultProfile = created.Profile.Name;
                }

                if (!string.IsNullOrEmpty(created.SessionPassword))
                {
                    workingPasswords[created.Profile.Name] = created.SessionPassword;
                }

                PersistProfiles();
                RebuildLabels(existingIdx);
                listView.SetFocus();
            }
        };

        Button editBtn = new() { Text = "_Edit", X = Pos.Right(addBtn) + 2, Y = 8 };
        editBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            int idx = listView.SelectedItem ?? -1;
            if (idx < 0 || idx >= workingProfiles.Count)
            {
                return;
            }

            ConnectionProfile current = workingProfiles[idx];
            bool isDef = current.Name.Equals(defaultProfile, StringComparison.OrdinalIgnoreCase);
            workingPasswords.TryGetValue(current.Name, out string? existingPw);
            ProfileEditOutcome? edited = ProfileEditorDialog.Show(app, current, isDef, providers, existingPw);
            if (edited is not null)
            {
                workingProfiles[idx] = edited.Profile;
                if (edited.MakeDefault)
                {
                    defaultProfile = edited.Profile.Name;
                }
                else if (isDef)
                {
                    defaultProfile = null;
                }

                if (!string.IsNullOrEmpty(edited.SessionPassword))
                {
                    workingPasswords[edited.Profile.Name] = edited.SessionPassword;
                }

                PersistProfiles();
                RebuildLabels(idx);
                listView.SetFocus();
            }
        };

        Button deleteBtn = new() { Text = "_Delete", X = Pos.Right(editBtn) + 2, Y = 8 };
        deleteBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            int idx = listView.SelectedItem ?? -1;
            if (idx < 0 || idx >= workingProfiles.Count)
            {
                return;
            }

            ConnectionProfile target = workingProfiles[idx];
            int? confirm = MessageBox.Query(
                app,
                "Delete Profile",
                $"Remove profile '{target.Name}' from profiles.json?",
                "Delete",
                "Cancel");

            if (confirm == 0)
            {
                workingProfiles.RemoveAt(idx);
                workingPasswords.Remove(target.Name);
                if (target.Name.Equals(defaultProfile, StringComparison.OrdinalIgnoreCase))
                {
                    defaultProfile = workingProfiles.FirstOrDefault()?.Name;
                }

                PersistProfiles();
                RebuildLabels(Math.Max(0, idx - 1));
            }
        };

        Label quickLabel = new() { Text = "── Quick Connect (ad-hoc, not saved) ─────────────────────────────────────────────", X = 1, Y = 10 };

        Label hostLbl = new() { Text = "Host:", X = 1, Y = 12 };
        TextField hostField = DialogStyles.StyleInput(new TextField { Text = "127.0.0.1", X = 11, Y = 12, Width = 24 });

        Label portLbl = new() { Text = "Port:", X = 38, Y = 12 };
        TextField portField = DialogStyles.StyleInput(new TextField { Text = "5432", X = 48, Y = 12, Width = 8 });

        CheckBox roCheck = new() { Text = "Read-Only", X = 60, Y = 12 };
        CheckBox sqliteQuickCheck = new() { Text = "SQLite", X = 73, Y = 12 };

        Label dbLbl = new() { Text = "Database:", X = 1, Y = 14 };
        TextField dbField = DialogStyles.StyleInput(new TextField { Text = "postgres", X = 11, Y = 14, Width = 24 });

        Label userLbl = new() { Text = "Username:", X = 1, Y = 16 };
        TextField userField = DialogStyles.StyleInput(new TextField { Text = "postgres", X = 11, Y = 16, Width = 24 });

        Label passLbl = new() { Text = "Password:", X = 38, Y = 16 };
        TextField passField = DialogStyles.StyleInput(new TextField { Text = string.Empty, X = 48, Y = 16, Width = 23, Secret = true });

        CheckBox showPassCheck = new() { Text = "Show", X = 72, Y = 16, Value = CheckState.UnChecked };
        showPassCheck.ValueChanged += (_, _) =>
        {
            passField.Secret = showPassCheck.Value != CheckState.Checked;
            passField.SetNeedsDraw();
        };

        sqliteQuickCheck.ValueChanged += (_, _) =>
        {
            bool sq = sqliteQuickCheck.Value == CheckState.Checked;
            dbLbl.Text = sq ? "File/Path:" : "Database:";
            hostField.Enabled = !sq;
            portField.Enabled = !sq;
            userField.Enabled = !sq;
            passField.Enabled = !sq;
            if (sq && string.Equals(dbField.Text?.Trim(), "postgres", StringComparison.OrdinalIgnoreCase))
            {
                dbField.Text = ":memory:";
            }

            dialog.SetNeedsDraw();
        };

        passField.Accepting += (_, args) =>
        {
            useQuickConnect = true;
            args.Handled = true;
            app.RequestStop(dialog);
        };

        Button connectBtn = new() { Text = "_Connect", IsDefault = workingProfiles.Count > 0 };
        connectBtn.Accepting += (_, args) =>
        {
            int idx = listView.SelectedItem ?? -1;
            if (idx >= 0 && idx < workingProfiles.Count)
            {
                selected = workingProfiles[idx];
                args.Handled = true;
                app.RequestStop(dialog);
            }
        };

        Button quickBtn = new() { Text = "_Quick Connect", IsDefault = workingProfiles.Count == 0 };
        quickBtn.Accepting += (_, args) =>
        {
            useQuickConnect = true;
            args.Handled = true;
            app.RequestStop(dialog);
        };

        Button cancelBtn = new() { Text = "C_lose" };
        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        listView.Accepting += (_, args) =>
        {
            int idx = listView.SelectedItem ?? -1;
            if (idx >= 0 && idx < workingProfiles.Count)
            {
                selected = workingProfiles[idx];
                args.Handled = true;
                app.RequestStop(dialog);
            }
        };

        dialog.Add(
            listLabel, listView,
            addBtn, editBtn, deleteBtn,
            quickLabel,
            hostLbl, hostField, portLbl, portField, roCheck, sqliteQuickCheck,
            dbLbl, dbField,
            userLbl, userField, passLbl, passField, showPassCheck);

        dialog.AddButton(connectBtn);
        dialog.AddButton(quickBtn);
        dialog.AddButton(cancelBtn);

        DialogStyles.FocusOnOpen(dialog, workingProfiles.Count > 0 ? listView : hostField);

        app.Run(dialog);
        dialog.Dispose();

        ProfilesConfig updatedConfig = new()
        {
            DefaultProfile = defaultProfile,
            Profiles = workingProfiles,
        };

        if (selected is not null)
        {
            workingPasswords.TryGetValue(selected.Name, out string? savedPw);
            return new ProfilePickerOutcome(selected, updatedConfig, savedPw);
        }

        if (useQuickConnect)
        {
            if (sqliteQuickCheck.Value == CheckState.Checked)
            {
                string path = string.IsNullOrWhiteSpace(dbField.Text) ? ":memory:" : dbField.Text.Trim();
                ConnectionProfile quickSqlite = new()
                {
                    Name = Path.GetFileName(path) is { Length: > 0 } fn ? fn : "sqlite",
                    Dialect = DatabaseDialect.Sqlite,
                    Database = path,
                    ReadOnly = roCheck.Value == CheckState.Checked,
                    BadgeColor = roCheck.Value == CheckState.Checked ? "red" : "green",
                };

                return new ProfilePickerOutcome(quickSqlite, updatedConfig);
            }

            int port = int.TryParse(portField.Text, CultureInfo.InvariantCulture, out int parsedPort) && parsedPort is > 0 and <= 65535
                ? parsedPort
                : 5432;

            ConnectionProfile quick = new()
            {
                Name = $"{dbField.Text}@{hostField.Text}",
                Dialect = DatabaseDialect.Postgres,
                Host = string.IsNullOrWhiteSpace(hostField.Text) ? "127.0.0.1" : hostField.Text.Trim(),
                Port = port,
                Database = string.IsNullOrWhiteSpace(dbField.Text) ? "postgres" : dbField.Text.Trim(),
                Username = string.IsNullOrWhiteSpace(userField.Text) ? "postgres" : userField.Text.Trim(),
                ReadOnly = roCheck.Value == CheckState.Checked,
                BadgeColor = roCheck.Value == CheckState.Checked ? "red" : "green",
            };

            string? quickPw = string.IsNullOrEmpty(passField.Text) ? null : passField.Text;
            return new ProfilePickerOutcome(quick, updatedConfig, quickPw);
        }

        return new ProfilePickerOutcome(null, updatedConfig);
    }
}
