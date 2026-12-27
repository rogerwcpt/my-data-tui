using System.Collections.ObjectModel;
using MyDb.Core.Export;
using MyDb.Core.Models;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace MyDb.Tui.Dialogs;

public sealed record ExportRequest(
    OutputFormat Format,
    string FilePath,
    bool ExportFullResultSet);

/// <summary>
/// Ctrl+E dialog configuring export format (CSV, XLSX, JSON, JSONL, Markdown),
/// output path, and full-result-set vs loaded-rows scope.
/// </summary>
public static class ExportResultsDialog
{
    public static ExportRequest? Show(IApplication app, QueryResult result)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(result);

        if (result.Columns.Count == 0)
        {
            return null;
        }

        ExportRequest? request = null;

        Dialog dialog = new()
        {
            Title = "Export Results (Ctrl+E)",
            Width = 74,
            Height = 16,
        };

        Label fmtLbl = new() { Text = "Format:", X = 1, Y = 1 };
        OutputFormat[] formats =
        [
            OutputFormat.Csv,
            OutputFormat.Xlsx,
            OutputFormat.Json,
            OutputFormat.Jsonl,
            OutputFormat.Markdown,
        ];
        ObservableCollection<string> fmtNames = new(
        [
            "CSV (.csv)",
            "Excel (.xlsx)",
            "JSON (.json)",
            "JSON Lines (.jsonl)",
            "Markdown (.md)",
        ]);

        ListView fmtList = new()
        {
            X = 10,
            Y = 1,
            Width = 28,
            Height = 5,
        };
        fmtList.SetSource(fmtNames);
        fmtList.SelectedItem = 0;

        Label pathLbl = new() { Text = "Path:", X = 1, Y = 7 };
        string defaultPath = Path.Combine(Environment.CurrentDirectory, $"export-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        TextField pathField = DialogStyles.StyleInput(new TextField
        {
            Text = defaultPath,
            X = 10,
            Y = 7,
            Width = Dim.Fill(1),
        });

        CheckBox? fullExportCheck = null;
        Label? scopeInfoLabel = null;
        if (result.WasTruncated)
        {
            fullExportCheck = new CheckBox
            {
                Text = $"Export full database result set (all rows, not just {result.Rows.Count:N0} loaded)",
                X = 1,
                Y = 9,
                Value = CheckState.Checked,
            };
        }
        else
        {
            scopeInfoLabel = new Label
            {
                Text = $"Scope: Complete result set ({result.Rows.Count:N0} row(s))",
                X = 1,
                Y = 9,
            };
        }

        Label errorLbl = new()
        {
            Text = string.Empty,
            X = 1,
            Y = 11,
            Width = Dim.Fill(1),
        };

        fmtList.ValueChanged += (_, _) =>
        {
            int idx = fmtList.SelectedItem ?? 0;
            if (idx >= 0 && idx < formats.Length && !string.IsNullOrWhiteSpace(pathField.Text))
            {
                string ext = ResultExporter.GetFileExtension(formats[idx]);
                pathField.Text = Path.ChangeExtension(pathField.Text, ext);
            }
        };

        Button exportBtn = new() { Text = "_Export", IsDefault = true };
        exportBtn.Accepting += (_, args) =>
        {
            int idx = fmtList.SelectedItem ?? 0;
            OutputFormat fmt = idx >= 0 && idx < formats.Length ? formats[idx] : OutputFormat.Csv;
            string targetPath = pathField.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(targetPath))
            {
                errorLbl.Text = "Export path cannot be empty.";
                args.Handled = true;
                return;
            }

            bool exportFull = fullExportCheck is null || fullExportCheck.Value == CheckState.Checked;
            request = new ExportRequest(fmt, targetPath, exportFull);
            args.Handled = true;
            app.RequestStop(dialog);
        };

        Button cancelBtn = new() { Text = "_Cancel" };
        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(fmtLbl, fmtList, pathLbl, pathField, errorLbl);
        if (fullExportCheck is not null)
        {
            dialog.Add(fullExportCheck);
        }
        else if (scopeInfoLabel is not null)
        {
            dialog.Add(scopeInfoLabel);
        }

        dialog.AddButton(exportBtn);
        dialog.AddButton(cancelBtn);
        DialogStyles.FocusOnOpen(dialog, fmtList);

        app.Run(dialog);
        dialog.Dispose();

        return request;
    }
}
