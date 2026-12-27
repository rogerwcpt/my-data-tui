using System.Collections.ObjectModel;
using System.Globalization;
using MyDb.Core.Config;
using MyDb.Tui.State;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace MyDb.Tui.Dialogs;

public sealed record SavedQueryOpenOutcome(
    SavedQueryFile File,
    string Sql,
    bool OpenInNewTab);

/// <summary>
/// Ctrl+L / Ctrl+S modals for browsing, loading, saving, and deleting SQL files under ~/.config/mydb/queries/.
/// </summary>
public static class SavedQueriesDialog
{
    public static SavedQueryOpenOutcome? ShowOpenDialog(IApplication app, SavedQueryStore store)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(store);

        SavedQueryOpenOutcome? outcome = null;
        IReadOnlyList<SavedQueryFile> currentFiles = store.List();
        ObservableCollection<string> labels = new(FormatFiles(currentFiles));

        Dialog dialog = new()
        {
            Title = $"Saved Queries ({store.QueriesDirectory}) [Ctrl+L]",
            Width = Dim.Percent(84),
            Height = Dim.Percent(76),
        };

        Label searchLbl = new() { Text = "Filter:", X = 1, Y = 0 };
        TextField searchField = new()
        {
            X = Pos.Right(searchLbl) + 1,
            Y = 0,
            Width = Dim.Fill(1),
        };

        ListView fileList = new()
        {
            X = 1,
            Y = 2,
            Width = Dim.Percent(42),
            Height = Dim.Fill(4),
        };
        fileList.SetSource(labels);

        FrameView previewFrame = new()
        {
            Title = "SQL Preview",
            X = Pos.Right(fileList) + 1,
            Y = 2,
            Width = Dim.Fill(1),
            Height = Dim.Fill(4),
        };

        Terminal.Gui.Editor.Editor previewEditor = new()
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ReadOnly = true,
            HighlightingDefinition = PostgreSqlHighlighting.Definition,
        };
        previewFrame.Add(previewEditor);

        void UpdatePreview()
        {
            int idx = fileList.SelectedItem ?? -1;
            if (idx >= 0 && idx < currentFiles.Count)
            {
                try
                {
                    previewEditor.Text = store.Read(currentFiles[idx]);
                }
                catch (IOException ex)
                {
                    previewEditor.Text = $"-- Unable to read file: {ex.Message}";
                }
            }
            else
            {
                previewEditor.Text = "-- No saved queries yet.\n-- Press Ctrl+S in any tab to save SQL into ~/.config/mydb/queries/.";
            }
        }

        void RefreshList()
        {
            string? filter = string.IsNullOrWhiteSpace(searchField.Text) ? null : searchField.Text;
            currentFiles = store.List(filter);
            labels.Clear();
            foreach (string line in FormatFiles(currentFiles))
            {
                labels.Add(line);
            }

            if (labels.Count > 0)
            {
                fileList.SelectedItem = 0;
            }

            UpdatePreview();
        }

        if (labels.Count > 0)
        {
            fileList.SelectedItem = 0;
        }

        UpdatePreview();

        searchField.TextChanged += (_, _) => RefreshList();
        fileList.ValueChanged += (_, _) => UpdatePreview();

        void OpenSelected(bool newTab)
        {
            int idx = fileList.SelectedItem ?? -1;
            if (idx >= 0 && idx < currentFiles.Count)
            {
                SavedQueryFile file = currentFiles[idx];
                outcome = new SavedQueryOpenOutcome(file, store.Read(file), newTab);
                app.RequestStop(dialog);
            }
        }

        fileList.Accepting += (_, args) =>
        {
            OpenSelected(newTab: false);
            args.Handled = true;
        };

        Button openBtn = new() { Text = "_Open in Tab", IsDefault = true };
        openBtn.Accepting += (_, args) =>
        {
            OpenSelected(newTab: false);
            args.Handled = true;
        };

        Button openNewBtn = new() { Text = "Open in _New Tab" };
        openNewBtn.Accepting += (_, args) =>
        {
            OpenSelected(newTab: true);
            args.Handled = true;
        };

        Button deleteBtn = new() { Text = "_Delete" };
        deleteBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            int idx = fileList.SelectedItem ?? -1;
            if (idx < 0 || idx >= currentFiles.Count)
            {
                return;
            }

            SavedQueryFile target = currentFiles[idx];
            int? confirm = MessageBox.Query(app, "Delete Saved Query", $"Delete '{target.RelativePath}'?", "Delete", "Cancel");
            if (confirm == 0)
            {
                store.Delete(target);
                RefreshList();
            }
        };

        Button cancelBtn = new() { Text = "_Cancel" };
        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(searchLbl, searchField, fileList, previewFrame);
        dialog.AddButton(openBtn);
        dialog.AddButton(openNewBtn);
        dialog.AddButton(deleteBtn);
        dialog.AddButton(cancelBtn);

        app.Run(dialog);
        dialog.Dispose();

        return outcome;
    }

    public static (SavedQueryFile? Saved, string? Error) ShowSaveDialog(
        IApplication app,
        SavedQueryStore store,
        string sql,
        string suggestedName)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(store);

        SavedQueryFile? saved = null;
        string? error = null;

        Dialog dialog = new()
        {
            Title = "Save Query (Ctrl+S)",
            Width = 64,
            Height = 10,
        };

        Label dirLbl = new()
        {
            Text = $"Folder: {store.QueriesDirectory}",
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
        };

        Label nameLbl = new() { Text = "Name:", X = 1, Y = 3 };
        TextField nameField = new()
        {
            Text = string.IsNullOrWhiteSpace(suggestedName) ? "my-query" : suggestedName,
            X = 8,
            Y = 3,
            Width = Dim.Fill(1),
        };

        Label hintLbl = new()
        {
            Text = "(Supports subfolders like 'reports/daily-revenue'; .sql added automatically)",
            X = 1,
            Y = 5,
            Width = Dim.Fill(1),
        };

        Button saveBtn = new() { Text = "_Save", IsDefault = true };
        saveBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            try
            {
                saved = store.Save(nameField.Text ?? string.Empty, sql);
                app.RequestStop(dialog);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                hintLbl.Text = $"Error: {ex.Message}";
                hintLbl.SetNeedsDraw();
            }
        };

        Button cancelBtn = new() { Text = "_Cancel" };
        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(dirLbl, nameLbl, nameField, hintLbl);
        dialog.AddButton(saveBtn);
        dialog.AddButton(cancelBtn);

        app.Run(dialog);
        dialog.Dispose();

        return (saved, error);
    }

    private static IEnumerable<string> FormatFiles(IReadOnlyList<SavedQueryFile> files)
    {
        foreach (SavedQueryFile f in files)
        {
            string ts = f.LastModified.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
            yield return $"{f.RelativePath}  ({ts})";
        }
    }
}
