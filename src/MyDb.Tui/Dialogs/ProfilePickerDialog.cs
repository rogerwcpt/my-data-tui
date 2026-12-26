using System.Collections.ObjectModel;
using System.Globalization;
using MyDb.Core.Models;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace MyDb.Tui.Dialogs;

public sealed class ProfilePickerDialog
{
    public static ConnectionProfile? Show(IApplication app, IReadOnlyList<ConnectionProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(app);

        ConnectionProfile? selected = null;
        bool useQuickConnect = false;

        Dialog dialog = new()
        {
            Title = "Connect to PostgreSQL Profile",
            Width = 74,
            Height = 20,
        };

        ObservableCollection<string> labels = new(profiles.Select(p =>
        {
            string ro = p.ReadOnly ? " [RO]" : " [RW]";
            return $"{p.Name,-16} {p.Username}@{p.Host}:{p.Port}/{p.Database}{ro}";
        }));

        Label listLabel = new()
        {
            Text = profiles.Count > 0
                ? "Configured profiles (~/.config/mydb/profiles.json):"
                : "No profiles found in ~/.config/mydb/profiles.json — use Quick Connect below:",
            X = 1,
            Y = 0,
        };

        ListView listView = new()
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Height = 7,
        };
        listView.SetSource(labels);
        if (profiles.Count > 0)
        {
            listView.SelectedItem = 0;
        }

        Label quickLabel = new() { Text = "── Quick Connect ─────────────────────────────────────────────────", X = 1, Y = 9 };
        Label hostLbl = new() { Text = "Host:", X = 1, Y = 10 };
        TextField hostField = new() { Text = "127.0.0.1", X = 7, Y = 10, Width = 24 };
        Label portLbl = new() { Text = "Port:", X = 33, Y = 10 };
        TextField portField = new() { Text = "5432", X = 39, Y = 10, Width = 8 };
        Label dbLbl = new() { Text = "DB:", X = 1, Y = 12 };
        TextField dbField = new() { Text = "postgres", X = 7, Y = 12, Width = 24 };
        Label userLbl = new() { Text = "User:", X = 33, Y = 12 };
        TextField userField = new() { Text = "postgres", X = 39, Y = 12, Width = 20 };
        CheckBox roCheck = new() { Text = "Read-Only", X = 1, Y = 14 };

        Button connectBtn = new() { Text = "_Connect Profile", IsDefault = profiles.Count > 0 };
        connectBtn.Accepting += (_, args) =>
        {
            int idx = listView.SelectedItem ?? -1;
            if (idx >= 0 && idx < profiles.Count)
            {
                selected = profiles[idx];
                args.Handled = true;
                app.RequestStop(dialog);
            }
        };

        Button quickBtn = new() { Text = "_Quick Connect", IsDefault = profiles.Count == 0 };
        quickBtn.Accepting += (_, args) =>
        {
            useQuickConnect = true;
            args.Handled = true;
            app.RequestStop(dialog);
        };

        Button cancelBtn = new() { Text = "C_ancel" };
        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        listView.Accepting += (_, args) =>
        {
            int idx = listView.SelectedItem ?? -1;
            if (idx >= 0 && idx < profiles.Count)
            {
                selected = profiles[idx];
                args.Handled = true;
                app.RequestStop(dialog);
            }
        };

        dialog.Add(listLabel, listView, quickLabel, hostLbl, hostField, portLbl, portField, dbLbl, dbField, userLbl, userField, roCheck);
        if (profiles.Count > 0)
        {
            dialog.AddButton(connectBtn);
        }

        dialog.AddButton(quickBtn);
        dialog.AddButton(cancelBtn);

        app.Run(dialog);
        dialog.Dispose();

        if (selected is not null)
        {
            return selected;
        }

        if (useQuickConnect)
        {
            int port = int.TryParse(portField.Text, CultureInfo.InvariantCulture, out int parsedPort) && parsedPort is > 0 and <= 65535
                ? parsedPort
                : 5432;

            return new ConnectionProfile
            {
                Name = $"{dbField.Text}@{hostField.Text}",
                Host = string.IsNullOrWhiteSpace(hostField.Text) ? "127.0.0.1" : hostField.Text.Trim(),
                Port = port,
                Database = string.IsNullOrWhiteSpace(dbField.Text) ? "postgres" : dbField.Text.Trim(),
                Username = string.IsNullOrWhiteSpace(userField.Text) ? "postgres" : userField.Text.Trim(),
                ReadOnly = roCheck.Value == CheckState.Checked,
                BadgeColor = roCheck.Value == CheckState.Checked ? "red" : "green",
            };
        }

        return null;
    }
}
