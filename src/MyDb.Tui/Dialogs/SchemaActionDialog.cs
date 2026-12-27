using System.Collections.ObjectModel;
using MyDb.Tui.State;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace MyDb.Tui.Dialogs;

public enum SchemaQuickAction
{
    None,
    GenerateSelect,
    InspectDdlSummary,
    CopyQualifiedName,
    InsertIdentifier,
}

/// <summary>
/// F10 / quick actions modal for a selected Schema Explorer table, view, or column.
/// </summary>
public static class SchemaActionDialog
{
    public static SchemaQuickAction Show(IApplication app, SchemaTreeNode node)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(node);

        List<(SchemaQuickAction Action, string Label)> options = [];

        if (node.Kind is SchemaNodeKind.Table or SchemaNodeKind.View && node.Table is not null)
        {
            options.Add((SchemaQuickAction.GenerateSelect, $"Generate SELECT ... LIMIT 100 for {node.Table.FullName}"));
            options.Add((SchemaQuickAction.InspectDdlSummary, $"Inspect CREATE TABLE DDL Summary ({node.Table.Columns.Count} cols)"));
            options.Add((SchemaQuickAction.CopyQualifiedName, $"Copy Qualified Name ({node.Table.FullName})"));
            options.Add((SchemaQuickAction.InsertIdentifier, $"Insert Name at Caret ({node.Table.Name})"));
        }
        else if (node.Kind == SchemaNodeKind.Column && node.Table is not null && node.Column is not null)
        {
            options.Add((SchemaQuickAction.InsertIdentifier, $"Insert Column Name ({node.Column.Name})"));
            options.Add((SchemaQuickAction.CopyQualifiedName, $"Copy Qualified Name ({node.Table.Name}.{node.Column.Name})"));
            options.Add((SchemaQuickAction.InspectDdlSummary, $"Inspect Parent Table DDL ({node.Table.FullName})"));
        }
        else if (node.Kind == SchemaNodeKind.Schema && !string.IsNullOrEmpty(node.SchemaName))
        {
            options.Add((SchemaQuickAction.CopyQualifiedName, $"Copy Schema Name ({node.SchemaName})"));
            options.Add((SchemaQuickAction.InsertIdentifier, $"Insert Schema Name ({node.SchemaName})"));
        }

        if (options.Count == 0)
        {
            return SchemaQuickAction.None;
        }

        SchemaQuickAction chosen = SchemaQuickAction.None;

        Dialog dialog = new()
        {
            Title = $"Actions — {node.Table?.FullName ?? node.SchemaName ?? node.DisplayText}",
            Width = 68,
            Height = 11,
        };

        ObservableCollection<string> items = new(options.Select(static o => o.Label));
        ListView listView = new()
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Height = 5,
        };
        listView.SetSource(items);
        listView.SelectedItem = 0;

        void Accept()
        {
            int idx = listView.SelectedItem ?? -1;
            if (idx >= 0 && idx < options.Count)
            {
                chosen = options[idx].Action;
                app.RequestStop(dialog);
            }
        }

        listView.Accepting += (_, args) =>
        {
            Accept();
            args.Handled = true;
        };

        Button runBtn = new() { Text = "_Run Action", IsDefault = true };
        runBtn.Accepting += (_, args) =>
        {
            Accept();
            args.Handled = true;
        };

        Button cancelBtn = new() { Text = "_Cancel" };
        cancelBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(listView);
        dialog.AddButton(runBtn);
        dialog.AddButton(cancelBtn);

        app.Run(dialog);
        dialog.Dispose();

        return chosen;
    }
}
