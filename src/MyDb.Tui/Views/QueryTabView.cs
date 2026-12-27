using MyDb.Completion;
using MyDb.Core.Models;
using MyDb.Core.Providers;
using MyDb.Tui.State;
using Terminal.Gui.ViewBase;
using CodeEditor = Terminal.Gui.Editor.Editor;

namespace MyDb.Tui.Views;

/// <summary>
/// Single SQL query tab bundling a Terminal.Gui.Editor instance with its dedicated ITabSession
/// (PostgreSQL or SQLite) and latest ResultTableSource.
/// </summary>
public sealed class QueryTabView : View, IAsyncDisposable
{
    public QueryTabView(
        string title,
        string documentUri,
        SqlEditorCompletionProvider completionProvider,
        ITabSession? session = null,
        string? initialSql = null)
    {
        Title = title;
        DocumentUri = documentUri;
        Width = Dim.Fill();
        Height = Dim.Fill();
        CanFocus = true;

        Editor = new CodeEditor
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            Multiline = true,
            HighlightingDefinition = PostgreSqlHighlighting.Definition,
            CompletionProvider = completionProvider,
        };

        if (!string.IsNullOrEmpty(initialSql))
        {
            Editor.Text = initialSql;
        }

        Add(Editor);
        Session = session;
    }

    public string DocumentUri { get; }
    public CodeEditor Editor { get; }
    public ITabSession? Session { get; private set; }
    public ResultTableSource TableSource { get; set; } = ResultTableSource.Empty;
    public bool IsRunning { get; set; }
    public CancellationTokenSource? ActiveExportCts { get; set; }
    public string StatusSummary { get; set; } = "Ready";
    public string? LastExecutedSql { get; set; }

    public void AttachProfile(
        ConnectionProfile profile,
        DatabaseProviderRegistry providers,
        string? passwordOverride = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(providers);

        if (Session is ITabSession oldSession)
        {
            _ = Task.Run(async () => await oldSession.DisposeAsync().ConfigureAwait(false));
        }

        Session = providers.CreateTabSession(profile, passwordOverride);
    }

    public string? GetExecutableSql()
    {
        if (Editor.HasSelection && !string.IsNullOrWhiteSpace(Editor.SelectedText))
        {
            return Editor.SelectedText;
        }

        string fullText = Editor.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(fullText))
        {
            return null;
        }

        SqlStatementSpan? span = SqlStatementSplitter.GetStatementAtCursor(fullText, Editor.CaretOffset);
        return span?.Text;
    }

    public void InsertTextAtCaret(string text)
    {
        if (string.IsNullOrEmpty(text) || Editor.Document is null)
        {
            return;
        }

        int offset = Math.Clamp(Editor.CaretOffset, 0, Editor.Document.TextLength);
        Editor.Document.Insert(offset, text);
        Editor.CaretOffset = offset + text.Length;
    }

    public async ValueTask DisposeAsync()
    {
        if (Session is not null)
        {
            await Session.DisposeAsync().ConfigureAwait(false);
            Session = null;
        }
    }
}
