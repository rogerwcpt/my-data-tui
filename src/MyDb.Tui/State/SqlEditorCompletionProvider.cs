using MyDb.Completion;
using MyDb.Schema;
using Terminal.Gui.Editor.Completion;
using Terminal.Gui.Editor.Document;
using Terminal.Gui.Input;
using EditorCompletionItem = Terminal.Gui.Editor.Completion.CompletionItem;
using SqlCompletionItem = MyDb.Completion.CompletionItem;

namespace MyDb.Tui.State;

/// <summary>
/// Bridges Terminal.Gui.Editor's built-in floating completion popover to MyDb.Completion's
/// lock-free FK-aware completion engine.
/// </summary>
public sealed class SqlEditorCompletionProvider : IEditorCompletionProvider
{
    private readonly Func<SchemaSnapshot> _snapshotProvider;
    private readonly Func<IReadOnlyDictionary<(string TableA, string TableB), int>?> _historyPairsProvider;
    private readonly Func<bool> _autoTriggerEnabled;

    public SqlEditorCompletionProvider(
        Func<SchemaSnapshot> snapshotProvider,
        Func<IReadOnlyDictionary<(string TableA, string TableB), int>?>? historyPairsProvider = null,
        Func<bool>? autoTriggerEnabled = null)
    {
        ArgumentNullException.ThrowIfNull(snapshotProvider);
        _snapshotProvider = snapshotProvider;
        _historyPairsProvider = historyPairsProvider ?? (() => null);
        _autoTriggerEnabled = autoTriggerEnabled ?? (() => true);
    }

    public IReadOnlyList<EditorCompletionItem> GetCompletions(TextDocument document, int caretOffset, string prefix)
    {
        ArgumentNullException.ThrowIfNull(document);
        SchemaSnapshot snapshot = _snapshotProvider();

        IReadOnlyList<SqlCompletionItem> items = SqlCompletionEngine.Complete(
            document.Text,
            caretOffset,
            snapshot,
            new CompletionOptions
            {
                MaxItems = 25,
                RecentJoinPairs = _historyPairsProvider(),
            });

        List<EditorCompletionItem> result = new(items.Count);
        foreach (SqlCompletionItem item in items)
        {
            string tag = item.Kind switch
            {
                CompletionItemKind.JoinSnippet => "[JOIN]",
                CompletionItemKind.OnCondition => "[ON]  ",
                CompletionItemKind.Column => "[COL] ",
                CompletionItemKind.Table => "[TBL] ",
                CompletionItemKind.View => "[VIEW]",
                CompletionItemKind.Cte => "[CTE] ",
                CompletionItemKind.Alias => "[ALS] ",
                CompletionItemKind.Schema => "[SCH] ",
                CompletionItemKind.Function => "[FN]  ",
                _ => "[KW]  ",
            };

            string displayLabel = string.IsNullOrWhiteSpace(item.Detail)
                ? $"{tag} {item.Label}"
                : $"{tag} {item.Label}  ({item.Detail})";

            result.Add(new EditorCompletionItem
            {
                Label = displayLabel,
                InsertText = item.InsertText,
            });
        }

        return result;
    }

    public bool ShouldTrigger(Key key)
    {
        if (!_autoTriggerEnabled())
        {
            return false;
        }

        char ch = (char)key.AsRune.Value;
        return ch == '.' || ch == ' ' || ch == '_' || char.IsLetter(ch);
    }
}
