using System.Collections.ObjectModel;
using System.Globalization;
using MyDb.Core.Config;
using MyDb.Core.Models;
using MyDb.Postgres;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace MyDb.Tui.Dialogs;

public sealed record ProfilePickerOutcome(
    ConnectionProfile? SelectedProfile,
    ProfilesConfig UpdatedConfig);

public static class ProfilePickerDialog
{
    public static ProfilePickerOutcome Show(
        IApplication app,
        ProfileStore profileStore,
        ProfilesConfig initialConfig,
        PostgresQueryExecutor testExecutor)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(profileStore);
        ArgumentNullException.ThrowIfNull(initialConfig);
        ArgumentNullException.ThrowIfNull(testExecutor);

        List<ConnectionProfile> workingProfiles = [.. initialConfig.Profiles];
        string? defaultProfile = initialConfig.DefaultProfile;

        ConnectionProfile? selected = null;
        bool useQuickConnect = false;

        Dialog dialog = new()
        {
            Title = "PostgreSQL Profiles & Connection Manager (Ctrl+P)",
            Width = 82,
            Height = 22,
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
            Height = 7,
        };
        listView.SetSource(labels);

        void RebuildLabels(int selectIndex = 0)
        {
            labels.Clear();
            foreach (ConnectionProfile p in workingProfiles)
            {
                string ro = p.ReadOnly ? "[RO]" : "[RW]";
                string def = p.Name.Equals(defaultProfile, StringComparison.OrdinalIgnoreCase) ? "*" : " ";
                labels.Add($"{def} {p.Name,-16} {p.Username}@{p.Host}:{p.Port}/{p.Database} {ro}");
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

        Button addBtn = new() { Text = "_Add", X = 1, Y = 9 };
        addBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            ProfileEditOutcome? created = ProfileEditorDialog.Show(app, existing: null, isCurrentlyDefault: workingProfiles.Count == 0, testExecutor);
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

                PersistProfiles();
                RebuildLabels(existingIdx);
            }
        };

        Button editBtn = new() { Text = "_Edit", X = Pos.Right(addBtn) + 2, Y = 9 };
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
            ProfileEditOutcome? edited = ProfileEditorDialog.Show(app, current, isDef, testExecutor);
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

                PersistProfiles();
                RebuildLabels(idx);
            }
        };

        Button deleteBtn = new() { Text = "_Delete", X = Pos.Right(editBtn) + 2, Y = 9 };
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
                if (target.Name.Equals(defaultProfile, StringComparison.OrdinalIgnoreCase))
                {
                    defaultProfile = workingProfiles.FirstOrDefault()?.Name;
                }

                PersistProfiles();
                RebuildLabels(Math.Max(0, idx - 1));
            }
        };

        Label quickLabel = new() { Text = "── Quick Connect (ad-hoc, not saved) ─────────────────────────────────────────", X = 1, Y = 11 };
        Label hostLbl = new() { Text = "Host:", X = 1, Y = 12 };
        TextField hostField = new() { Text = "127.0.0.1", X = 7, Y = 12, Width = 24 };
        Label portLbl = new() { Text = "Port:", X = 33, Y = 12 };
        TextField portField = new() { Text = "5432", X = 39, Y = 12, Width = 8 };
        Label dbLbl = new() { Text = "DB:", X = 1, Y = 14 };
        TextField dbField = new() { Text = "postgres", X = 7, Y = 14, Width = 24 };
        Label userLbl = new() { Text = "User:", X = 33, Y = 14 };
        TextField userField = new() { Text = "postgres", X = 39, Y = 14, Width = 20 };
        CheckBox roCheck = new() { Text = "Read-Only", X = 1, Y = 16 };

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
            quickLabel, hostLbl, hostField, portLbl, portField, dbLbl, dbField, userLbl, userField, roCheck);

        dialog.AddButton(connectBtn);
        dialog.AddButton(quickBtn);
        dialog.AddButton(cancelBtn);

        app.Run(dialog);
        dialog.Dispose();

        ProfilesConfig updatedConfig = new()
        {
            DefaultProfile = defaultProfile,
            Profiles = workingProfiles,
        };

        if (selected is not null)
        {
            return new ProfilePickerOutcome(selected, updatedConfig);
        }

        if (useQuickConnect)
        {
            int port = int.TryParse(portField.Text, CultureInfo.InvariantCulture, out int parsedPort) && parsedPort is > 0 and <= 65535
                ? parsedPort
                : 5432;

            ConnectionProfile quick = new()
            {
                Name = $"{dbField.Text}@{hostField.Text}",
                Host = string.IsNullOrWhiteSpace(hostField.Text) ? "127.0.0.1" : hostField.Text.Trim(),
                Port = port,
                Database = string.IsNullOrWhiteSpace(dbField.Text) ? "postgres" : dbField.Text.Trim(),
                Username = string.IsNullOrWhiteSpace(userField.Text) ? "postgres" : userField.Text.Trim(),
                ReadOnly = roCheck.Value == CheckState.Checked,
                BadgeColor = roCheck.Value == CheckState.Checked ? "red" : "green",
            };

            return new ProfilePickerOutcome(quick, updatedConfig);
        }

        return new ProfilePickerOutcome(null, updatedConfig);
    }
}
