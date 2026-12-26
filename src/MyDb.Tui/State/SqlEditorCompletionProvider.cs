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
    private bool _explicitTrigger;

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
        bool wasExplicit = _explicitTrigger;
        _explicitTrigger = false;

        string text = document.Text;

        // During normal typing (not Ctrl+Space), only auto-popup on dot-qualified expressions (e.g. "u." or "u.em")
        // so typing aliases like "FROM users u" + Enter is never hijacked.
        if (!wasExplicit && !_autoTriggerEnabled())
        {
            return [];
        }

        if (!wasExplicit && !IsDotQualifiedAt(text, caretOffset))
        {
            return [];
        }

        SchemaSnapshot snapshot = _snapshotProvider();

        IReadOnlyList<SqlCompletionItem> items = SqlCompletionEngine.Complete(
            text,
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
        if (key == Key.Space.WithCtrl)
        {
            _explicitTrigger = true;
            return true;
        }

        return false;
    }

    private static bool IsDotQualifiedAt(string text, int caretOffset)
    {
        int i = Math.Clamp(caretOffset, 0, text.Length) - 1;
        while (i >= 0 && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
        {
            i--;
        }

        return i >= 0 && text[i] == '.';
    }
}
