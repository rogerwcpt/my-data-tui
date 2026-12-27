using MyDb.Completion;
using MyDb.Core.Models;
using MyDb.Postgres;
using MyDb.Tui.State;
using Terminal.Gui.ViewBase;
using CodeEditor = Terminal.Gui.Editor.Editor;

namespace MyDb.Tui.Views;

/// <summary>
/// Single SQL query tab bundling a Terminal.Gui.Editor instance with its dedicated PostgresTabSession
/// and latest ResultTableSource.
/// </summary>
public sealed class QueryTabView : View, IAsyncDisposable
{
    public QueryTabView(
        string title,
        SqlEditorCompletionProvider completionProvider,
        ConnectionProfile? profile = null,
        string? passwordOverride = null,
        string? initialSql = null)
    {
        Title = title;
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

        if (profile is not null)
        {
            AttachProfile(profile, passwordOverride);
        }
    }

    public CodeEditor Editor { get; }
    public PostgresTabSession? Session { get; private set; }
    public ResultTableSource TableSource { get; set; } = ResultTableSource.Empty;
    public bool IsRunning { get; set; }
    public string StatusSummary { get; set; } = "Ready";
    public string? LastExecutedSql { get; set; }

    public void AttachProfile(ConnectionProfile profile, string? passwordOverride = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (Session is PostgresTabSession oldSession)
        {
            _ = Task.Run(async () => await oldSession.DisposeAsync().ConfigureAwait(false));
        }

        Session = new PostgresTabSession(profile, passwordOverride);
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
