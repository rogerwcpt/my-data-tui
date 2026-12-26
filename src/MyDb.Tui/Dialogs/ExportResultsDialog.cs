using System.Collections.ObjectModel;
using MyDb.Core.Export;
using MyDb.Core.Models;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace MyDb.Tui.Dialogs;

/// <summary>
/// Ctrl+E dialog exporting the active QueryResult to CSV, JSON, JSONL, or Markdown.
/// </summary>
public static class ExportResultsDialog
{
    public static (bool Exported, string? Message) Show(IApplication app, QueryResult result)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(result);

        if (result.Columns.Count == 0)
        {
            return (false, "No query results to export.");
        }

        bool exported = false;
        string? message = null;

        Dialog dialog = new()
        {
            Title = "Export Results (Ctrl+E)",
            Width = 68,
            Height = 13,
        };

        Label fmtLbl = new() { Text = "Format:", X = 1, Y = 1 };
        OutputFormat[] formats = [OutputFormat.Csv, OutputFormat.Json, OutputFormat.Jsonl, OutputFormat.Markdown];
        ObservableCollection<string> fmtNames = new(["CSV (.csv)", "JSON (.json)", "JSON Lines (.jsonl)", "Markdown (.md)"]);

        ListView fmtList = new()
        {
            X = 10,
            Y = 1,
            Width = 26,
            Height = 4,
        };
        fmtList.SetSource(fmtNames);
        fmtList.SelectedItem = 0;

        Label pathLbl = new() { Text = "Path:", X = 1, Y = 6 };
        string defaultPath = Path.Combine(Environment.CurrentDirectory, $"export-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        TextField pathField = new()
        {
            Text = defaultPath,
            X = 10,
            Y = 6,
            Width = Dim.Fill(1),
        };

        fmtList.ValueChanged += (_, _) =>
        {
            int idx = fmtList.SelectedItem ?? 0;
            if (idx >= 0 && idx < formats.Length && !string.IsNullOrWhiteSpace(pathField.Text))
            {
                string ext = formats[idx] switch
                {
                    OutputFormat.Csv => ".csv",
                    OutputFormat.Json => ".json",
                    OutputFormat.Jsonl => ".jsonl",
                    OutputFormat.Markdown => ".md",
                    _ => ".txt",
                };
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
                message = "Export path cannot be empty.";
                return;
            }

            try
            {
                string? dir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                using StreamWriter sw = new(targetPath, append: false);
                ResultExporter.Write(result, fmt, sw);
                exported = true;
                message = $"Exported {result.Rows.Count} row(s) as {fmt} to {targetPath}";
            }
            catch (Exception ex)
            {
                exported = false;
                message = $"Export failed: {ex.Message}";
            }

            args.Handled = true;
            app.RequestStop(dialog);
        };

        Button cancelBtn = new() { Text = "_Cancel" };
        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(fmtLbl, fmtList, pathLbl, pathField);
        dialog.AddButton(exportBtn);
        dialog.AddButton(cancelBtn);

        app.Run(dialog);
        dialog.Dispose();

        return (exported, message);
    }
}
