using System.Collections.ObjectModel;
using System.Globalization;
using MyDb.Core.History;
using MyDb.Core.Models;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace MyDb.Tui.Dialogs;

/// <summary>
/// Ctrl+R searchable query history modal backed by HistoryStore (history.jsonl).
/// </summary>
public static class HistorySearchDialog
{
    public static string? Show(IApplication app, HistoryStore historyStore, string? profileFilter = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(historyStore);

        string? chosenSql = null;
        IReadOnlyList<QueryHistoryEntry> currentEntries = historyStore.ReadRecent(200, profile: profileFilter);
        ObservableCollection<string> displayRows = new(FormatEntries(currentEntries));

        Dialog dialog = new()
        {
            Title = "Query History (Ctrl+R)",
            Width = Dim.Percent(80),
            Height = Dim.Percent(70),
        };

        Label searchLabel = new() { Text = "Search:", X = 1, Y = 0 };
        TextField searchField = new()
        {
            X = Pos.Right(searchLabel) + 1,
            Y = 0,
            Width = Dim.Fill(1),
        };

        ListView listView = new()
        {
            X = 1,
            Y = 2,
            Width = Dim.Fill(1),
            Height = Dim.Fill(4),
        };
        listView.SetSource(displayRows);
        if (displayRows.Count > 0)
        {
            listView.SelectedItem = 0;
        }

        void RefreshFilter()
        {
            string? query = string.IsNullOrWhiteSpace(searchField.Text) ? null : searchField.Text;
            currentEntries = historyStore.ReadRecent(200, profile: profileFilter, search: query);
            displayRows.Clear();
            foreach (string line in FormatEntries(currentEntries))
            {
                displayRows.Add(line);
            }

            if (displayRows.Count > 0)
            {
                listView.SelectedItem = 0;
            }
        }

        searchField.TextChanged += (_, _) => RefreshFilter();

        void AcceptSelected()
        {
            int idx = listView.SelectedItem ?? -1;
            if (idx >= 0 && idx < currentEntries.Count)
            {
                chosenSql = currentEntries[idx].Sql;
                app.RequestStop(dialog);
            }
        }

        listView.Accepting += (_, args) =>
        {
            AcceptSelected();
            args.Handled = true;
        };

        Button insertBtn = new() { Text = "_Load into Tab", IsDefault = true };
        insertBtn.Accepting += (_, args) =>
        {
            AcceptSelected();
            args.Handled = true;
        };

        Button cancelBtn = new() { Text = "_Cancel" };
        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(searchLabel, searchField, listView);
        dialog.AddButton(insertBtn);
        dialog.AddButton(cancelBtn);

        app.Run(dialog);
        dialog.Dispose();

        return chosenSql;
    }

    private static IEnumerable<string> FormatEntries(IReadOnlyList<QueryHistoryEntry> entries)
    {
        foreach (QueryHistoryEntry e in entries)
        {
            string status = e.Ok ? "OK " : "ERR";
            string ts = e.Timestamp.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
            string flatSql = e.Sql.Replace("\r\n", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
            if (flatSql.Length > 100)
            {
                flatSql = flatSql[..99] + "…";
            }

            yield return $"[{ts}] {status} ({e.Rows}r/{e.ElapsedMs}ms) {flatSql}";
        }
    }
}
