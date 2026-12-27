using System.Collections.ObjectModel;
using MyDb.Core.Export;
using MyDb.Tui.State;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace MyDb.Tui.Dialogs;

/// <summary>
/// Ctrl+Y dialog for copying the selected grid cell or row as raw text, JSON, CSV, or PostgreSQL INSERT.
/// </summary>
public static class CopyResultsDialog
{
    public static (bool Copied, string? StatusMessage) Show(
        IApplication app,
        ResultTableSource source,
        int row,
        int col,
        string? lastExecutedSql)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(source);

        string?[]? rawRow = source.GetRawRow(row);
        if (source.Columns == 0 || rawRow is null)
        {
            return (false, "No cell or row selected to copy.");
        }

        int safeCol = Math.Clamp(col, 0, source.Columns - 1);
        string inferredTable = ResultClipboardFormatter.InferTargetTableName(lastExecutedSql);

        bool copied = false;
        string? statusMessage = null;

        Dialog dialog = new()
        {
            Title = "Copy Cell / Row (Ctrl+Y)",
            Width = 74,
            Height = 16,
        };

        ObservableCollection<string> modes = new(
        [
            $"Selected Cell ({source.Result.Columns[safeCol].Name})",
            "Selected Row as JSON",
            "Selected Row as CSV",
            "Selected Row as INSERT INTO ...",
        ]);

        ListView modeList = new()
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Height = 4,
        };
        modeList.SetSource(modes);
        modeList.SelectedItem = 0;

        Label tableLbl = new() { Text = "INSERT Table:", X = 1, Y = 6 };
        TextField tableField = new()
        {
            Text = inferredTable,
            X = Pos.Right(tableLbl) + 1,
            Y = 6,
            Width = Dim.Fill(1),
        };

        Label previewLbl = new() { Text = "Preview:", X = 1, Y = 8 };
        Label previewText = new()
        {
            X = 1,
            Y = 9,
            Width = Dim.Fill(1),
            Height = 3,
        };

        string BuildPayload()
        {
            int idx = modeList.SelectedItem ?? 0;
            return idx switch
            {
                0 => ResultClipboardFormatter.FormatCell(source.Result.Columns, rawRow, safeCol),
                1 => ResultClipboardFormatter.FormatRowAsJson(source.Result.Columns, rawRow, indented: true),
                2 => ResultClipboardFormatter.FormatRowAsCsv(source.Result.Columns, rawRow),
                3 => ResultClipboardFormatter.FormatRowAsInsert(source.Result.Columns, rawRow, tableField.Text ?? inferredTable),
                _ => string.Empty,
            };
        }

        void RefreshPreview()
        {
            string payload = BuildPayload();
            string flat = payload.Replace("\r\n", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
            previewText.Text = flat.Length > 200 ? flat[..199] + "…" : flat;
        }

        modeList.ValueChanged += (_, _) => RefreshPreview();
        tableField.TextChanged += (_, _) => RefreshPreview();
        RefreshPreview();

        void PerformCopy()
        {
            string payload = BuildPayload();
            int idx = modeList.SelectedItem ?? 0;
            string label = idx switch
            {
                0 => "cell value",
                1 => "row as JSON",
                2 => "row as CSV",
                3 => "INSERT statement",
                _ => "selection",
            };

            bool ok = app.Clipboard?.TrySetClipboardData(payload) ?? false;
            copied = ok;
            statusMessage = ok
                ? $"Copied {label} ({payload.Length} chars) to clipboard."
                : $"Clipboard unavailable in this terminal; prepared {label} ({payload.Length} chars).";
            app.RequestStop(dialog);
        }

        modeList.Accepting += (_, args) =>
        {
            PerformCopy();
            args.Handled = true;
        };

        Button copyBtn = new() { Text = "_Copy", IsDefault = true };
        copyBtn.Accepting += (_, args) =>
        {
            PerformCopy();
            args.Handled = true;
        };

        Button cancelBtn = new() { Text = "C_ancel" };
        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(modeList, tableLbl, tableField, previewLbl, previewText);
        dialog.AddButton(copyBtn);
        dialog.AddButton(cancelBtn);

        app.Run(dialog);
        dialog.Dispose();

        return (copied, statusMessage);
    }
}
