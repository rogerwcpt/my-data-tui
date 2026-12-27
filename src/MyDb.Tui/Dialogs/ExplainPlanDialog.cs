using System.Globalization;
using MyDb.Core.Explain;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace MyDb.Tui.Dialogs;

/// <summary>
/// Interactive collapsible EXPLAIN / EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) plan tree visualizer.
/// </summary>
public static class ExplainPlanDialog
{
    private sealed class ExplainNodeTreeBuilder : ITreeBuilder<ExplainPlanNode>
    {
        public bool SupportsCanExpand => true;
        public bool CanExpand(ExplainPlanNode toExpand) => toExpand.Children.Count > 0;
        public IEnumerable<ExplainPlanNode> GetChildren(ExplainPlanNode forObject) => forObject.Children;
    }

    public static string? Show(IApplication app, ExplainPlanResult plan, bool analyzed)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(plan);

        string? statusMessage = null;
        double rootCost = plan.Root.TotalCost;
        double? rootActual = plan.ExecutionTimeMs ?? plan.Root.ActualTotalTimeMs;

        Dialog dialog = new()
        {
            Title = analyzed ? "Query Plan — EXPLAIN (ANALYZE, BUFFERS)" : "Query Plan — EXPLAIN (Estimated)",
            Width = Dim.Percent(88),
            Height = Dim.Percent(82),
        };

        string timingSummary = analyzed
            ? string.Format(
                CultureInfo.InvariantCulture,
                "Planning: {0:F2} ms | Execution: {1:F2} ms | Total Cost: {2:F2}",
                plan.PlanningTimeMs ?? 0,
                plan.ExecutionTimeMs ?? 0,
                rootCost)
            : string.Format(
                CultureInfo.InvariantCulture,
                "Estimated Total Cost: {0:F2} | Est Rows: {1:F0}  (Run with ANALYZE for actual timings & buffers)",
                rootCost,
                plan.Root.PlanRows);

        Label summaryLbl = new()
        {
            Text = timingSummary,
            X = 1,
            Y = 0,
            Width = Dim.Fill(1),
        };

        TreeView<ExplainPlanNode> tree = new()
        {
            X = 1,
            Y = 2,
            Width = Dim.Fill(1),
            Height = Dim.Percent(58),
            TreeBuilder = new ExplainNodeTreeBuilder(),
            AspectGetter = node => node.FormatHeader(rootCost, rootActual),
        };
        tree.AddObject(plan.Root);
        ExpandAll(tree, plan.Root);
        tree.SelectedObject = plan.Root;

        FrameView detailFrame = new()
        {
            Title = "Selected Node Details",
            X = 1,
            Y = Pos.Bottom(tree),
            Width = Dim.Fill(1),
            Height = Dim.Fill(3),
        };

        Terminal.Gui.Editor.Editor detailEditor = new()
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ReadOnly = true,
            WordWrap = true,
            Text = plan.Root.FormatDetails(),
        };
        detailFrame.Add(detailEditor);

        tree.SelectionChanged += (_, args) =>
        {
            ExplainPlanNode? node = args.NewValue ?? tree.SelectedObject;
            if (node is not null)
            {
                detailEditor.Text = node.FormatDetails();
            }
        };

        Button copyTreeBtn = new() { Text = "Copy _Tree" };
        copyTreeBtn.Accepting += (_, args) =>
        {
            string textTree = ExplainPlanParser.FormatAsTextTree(plan);
            bool ok = app.Clipboard?.TrySetClipboardData(textTree) ?? false;
            statusMessage = ok ? "Copied EXPLAIN plan tree to clipboard." : "Clipboard unavailable in this terminal.";
            args.Handled = true;
            app.RequestStop(dialog);
        };

        Button copyJsonBtn = new() { Text = "Copy _JSON" };
        copyJsonBtn.Accepting += (_, args) =>
        {
            bool ok = app.Clipboard?.TrySetClipboardData(plan.RawJson) ?? false;
            statusMessage = ok ? "Copied raw EXPLAIN JSON to clipboard." : "Clipboard unavailable in this terminal.";
            args.Handled = true;
            app.RequestStop(dialog);
        };

        Button closeBtn = new() { Text = "_Close", IsDefault = true };
        closeBtn.Accepting += (_, args) =>
        {
            args.Handled = true;
            app.RequestStop(dialog);
        };

        dialog.Add(summaryLbl, tree, detailFrame);
        dialog.AddButton(copyTreeBtn);
        dialog.AddButton(copyJsonBtn);
        dialog.AddButton(closeBtn);

        app.Run(dialog);
        dialog.Dispose();

        return statusMessage;
    }

    private static void ExpandAll(TreeView<ExplainPlanNode> tree, ExplainPlanNode node)
    {
        if (node.Children.Count == 0)
        {
            return;
        }

        tree.Expand(node);
        foreach (ExplainPlanNode child in node.Children)
        {
            ExpandAll(tree, child);
        }
    }
}
