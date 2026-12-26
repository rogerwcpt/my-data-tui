using MyDb.Completion;
using MyDb.Core.Config;
using MyDb.Core.History;
using MyDb.Core.Models;
using MyDb.Core.Safety;
using MyDb.Postgres;
using MyDb.Schema;
using MyDb.Tui.Dialogs;
using MyDb.Tui.State;
using Terminal.Gui.App;
using Terminal.Gui.Configuration;
using Terminal.Gui.Drawing;
using Terminal.Gui.Editor;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace MyDb.Tui.Views;

/// <summary>
/// Main three-pane DataGrip-inspired TUI workspace:
/// Collapsible Schema Explorer (left), Multi-tab SQL Editor (top-right),
/// Virtualized Results Grid + Toggleable Vertical Cell Inspector (bottom-right).
/// </summary>
public sealed class MainWindow : Window
{
    private readonly IApplication _app;
    private readonly ProfileStore _profileStore;
    private readonly SettingsStore _settingsStore;
    private readonly HistoryStore _historyStore;
    private readonly PostgresQueryExecutor _pooledExecutor;
    private readonly PostgresSchemaIntrospector _introspector;
    private readonly SchemaCache _schemaCache = new();
    private readonly SqlEditorCompletionProvider _completionProvider;

    private AppSettings _settings;
    private ProfilesConfig _profilesConfig;
    private ConnectionProfile? _activeProfile;
    private string? _activePasswordOverride;
    private IReadOnlyDictionary<(string TableA, string TableB), int>? _recentJoinPairs;

    private readonly View _headerBar;
    private readonly Label _profileBadgeLabel;
    private readonly Label _statusInfoLabel;

    private readonly FrameView _schemaPane;
    private readonly TreeView<SchemaTreeNode> _schemaTree;

    private readonly View _rightContainer;
    private readonly FrameView _editorFrame;
    private readonly Tabs _editorTabs;

    private readonly FrameView _resultsFrame;
    private readonly TableView _resultsTable;
    private readonly FrameView _inspectorFrame;
    private readonly Terminal.Gui.Editor.Editor _inspectorText;

    private readonly StatusBar _statusBar;

    private readonly List<QueryTabView> _tabs = [];
    private int _tabCounter;
    private bool _schemaVisible = true;
    private bool _inspectorVisible;

    public MainWindow(
        IApplication app,
        string? configDirectory = null,
        string? initialProfileName = null)
    {
        _app = app;
        _profileStore = new ProfileStore(configDirectory);
        _settingsStore = new SettingsStore(configDirectory);
        _historyStore = new HistoryStore(configDirectory);
        _pooledExecutor = new PostgresQueryExecutor();
        _introspector = new PostgresSchemaIntrospector(_pooledExecutor);

        _settings = _settingsStore.Load();
        _inspectorVisible = _settings.InspectorVisible;

        ProfileLoadResult loadResult = _profileStore.Load();
        _profilesConfig = loadResult.Config;
        _recentJoinPairs = LoadRecentJoinPairs();

        _completionProvider = new SqlEditorCompletionProvider(
            snapshotProvider: () => _activeProfile is not null
                ? _schemaCache.GetOrEmpty(_activeProfile.Name)
                : SchemaSnapshot.Empty,
            historyPairsProvider: () => _recentJoinPairs,
            autoTriggerEnabled: () => _settings.AutoTriggerCompletion);

        Title = "mydb — PostgreSQL TUI";
        X = 0;
        Y = 0;
        Width = Dim.Fill();
        Height = Dim.Fill();

        ApplyTheme(_settings.Theme);

        // Top persistent header / connection badge bar
        _headerBar = new View
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = 1,
        };

        _profileBadgeLabel = new Label
        {
            X = 0,
            Y = 0,
            Width = Dim.Auto(),
            Height = 1,
            Text = " [DISCONNECTED] ",
        };

        _statusInfoLabel = new Label
        {
            X = Pos.Right(_profileBadgeLabel) + 1,
            Y = 0,
            Width = Dim.Fill(),
            Height = 1,
            Text = "Press Ctrl+P to connect to a PostgreSQL profile",
        };

        _headerBar.Add(_profileBadgeLabel, _statusInfoLabel);

        // Left pane: Collapsible Schema Explorer
        _schemaPane = new FrameView
        {
            Title = "Schema (F5)",
            X = 0,
            Y = 1,
            Width = Dim.Percent(24),
            Height = Dim.Fill(1),
            CanFocus = true,
        };

        _schemaTree = new TreeView<SchemaTreeNode>
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            CanFocus = true,
        };
        _schemaTree.Accepting += OnSchemaNodeActivated;
        _schemaPane.Add(_schemaTree);

        // Right container: Top Editor + Bottom Results/Inspector
        _rightContainer = new View
        {
            X = Pos.Right(_schemaPane),
            Y = 1,
            Width = Dim.Fill(),
            Height = Dim.Fill(1),
            CanFocus = true,
        };

        _editorFrame = new FrameView
        {
            Title = "SQL Editor (Ctrl+Enter/F9: Run | Ctrl+Space: Complete | Ctrl+T: New Tab)",
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Percent(48),
            CanFocus = true,
        };

        _editorTabs = new Tabs
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            CanFocus = true,
        };
        _editorTabs.ValueChanged += (_, _) => SyncActiveTabToResults();
        _editorFrame.Add(_editorTabs);

        _resultsFrame = new FrameView
        {
            Title = "Results (F6: Sort | F7: Inspector | Ctrl+E: Export)",
            X = 0,
            Y = Pos.Bottom(_editorFrame),
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            CanFocus = true,
        };

        _resultsTable = new TableView
        {
            X = 0,
            Y = 0,
            Width = _inspectorVisible ? Dim.Percent(60) : Dim.Fill(),
            Height = Dim.Fill(),
            NullSymbol = "NULL",
            FullRowSelect = false,
            CanFocus = true,
            Table = ResultTableSource.Empty,
        };
        _resultsTable.ValueChanged += (_, _) => UpdateInspectorForSelection();

        _inspectorFrame = new FrameView
        {
            Title = "Cell Inspector (F7)",
            X = Pos.Right(_resultsTable),
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            Visible = _inspectorVisible,
            CanFocus = true,
        };

        _inspectorText = new Terminal.Gui.Editor.Editor
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ReadOnly = true,
            WordWrap = true,
            CanFocus = true,
            HighlightingDefinition = Terminal.Gui.Editor.Highlighting.HighlightingManager.Instance.GetDefinition("JSON"),
            Text = CellInspectorFormatter.FormatCellAndRecord(ResultTableSource.Empty, -1, -1),
        };
        _inspectorFrame.Add(_inspectorText);

        _resultsFrame.Add(_resultsTable, _inspectorFrame);
        _rightContainer.Add(_editorFrame, _resultsFrame);

        // Bottom StatusBar with shortcuts (compact single labels so all shortcuts fit on one row)
        _statusBar = new StatusBar(
        [
            new Shortcut(Key.F9, "Run", () => _ = ExecuteActiveTabAsync()),
            new Shortcut(Key.K.WithCtrl, "Cancel", CancelActiveQuery),
            new Shortcut(Key.F5, "Schema", () => _ = RefreshSchemaAsync()),
            new Shortcut(Key.B.WithCtrl, "Tree", ToggleSchemaPane),
            new Shortcut(Key.F7, "Inspect", ToggleInspectorPane),
            new Shortcut(Key.R.WithCtrl, "History", OpenHistoryModal),
            new Shortcut(Key.E.WithCtrl, "Export", OpenExportModal),
            new Shortcut(Key.P.WithCtrl, "Profile", OpenProfilePicker),
            new Shortcut(Key.Q.WithCtrl, "Quit", RequestQuit),
        ])
        {
            Y = Pos.AnchorEnd(1),
        };

        Add(_headerBar, _schemaPane, _rightContainer, _statusBar);

        // Create initial query tab
        AddNewTab("-- Write PostgreSQL SQL here. Press Ctrl+Space for FK-aware JOIN completion.\n-- Press Ctrl+Enter or F9 to execute the statement at caret.\nSELECT 1 AS hello;\n");

        // Focus SQL editor as soon as the window starts running
        IsRunningChanged += (_, args) =>
        {
            if (args.Value)
            {
                ActiveTab?.Editor.SetFocus();
            }
        };

        // Handle global workspace shortcuts via KeyDown
        KeyDown += OnWorkspaceKeyDown;

        // Auto-connect to requested or default profile once UI initializes
        ConnectionProfile? initialProfile = ProfileStore.ResolveProfile(_profilesConfig, initialProfileName);
        if (initialProfile is not null)
        {
            ConnectProfile(initialProfile, promptPasswordIfMissing: false);
        }
        else if (loadResult.Warnings.Count > 0)
        {
            SetStatus(loadResult.Warnings[0]);
        }
    }

    private QueryTabView? ActiveTab => _editorTabs.Value as QueryTabView ?? _tabs.FirstOrDefault();

    private void OnWorkspaceKeyDown(object? sender, Key key)
    {
        if (key == Key.F2)
        {
            key.Handled = true;
            if (!_schemaVisible)
            {
                ToggleSchemaPane();
            }

            _schemaTree.SetFocus();
            return;
        }

        if (key == Key.F3)
        {
            key.Handled = true;
            ActiveTab?.Editor.SetFocus();
            return;
        }

        if (key == Key.F4)
        {
            key.Handled = true;
            _resultsTable.SetFocus();
            return;
        }

        if (key == Key.Enter.WithCtrl || key == Key.F9)
        {
            key.Handled = true;
            _ = ExecuteActiveTabAsync();
            return;
        }

        if (key == Key.T.WithCtrl)
        {
            key.Handled = true;
            AddNewTab();
            return;
        }

        if (key == Key.W.WithCtrl)
        {
            key.Handled = true;
            CloseActiveTab();
            return;
        }

        if (key == Key.F.WithCtrl)
        {
            key.Handled = true;
            OpenFindReplace();
            return;
        }

        if (key == Key.O.WithCtrl)
        {
            key.Handled = true;
            OpenInExternalEditor();
            return;
        }

        if (key == Key.F6)
        {
            key.Handled = true;
            SortCurrentColumn();
            return;
        }

        if (key == Key.F8)
        {
            key.Handled = true;
            ToggleTheme();
        }
    }

    private void AddNewTab(string? initialSql = null)
    {
        _tabCounter++;
        QueryTabView tab = new(
            title: $"Query {_tabCounter}",
            completionProvider: _completionProvider,
            profile: _activeProfile,
            passwordOverride: _activePasswordOverride,
            initialSql: initialSql);

        _tabs.Add(tab);
        _editorTabs.Add(tab);
        _editorTabs.Value = tab;
        tab.Editor.SetFocus();
        SyncActiveTabToResults();
    }

    private void CloseActiveTab()
    {
        if (_tabs.Count <= 1 || ActiveTab is not QueryTabView tab)
        {
            return;
        }

        _tabs.Remove(tab);
        _editorTabs.Remove(tab);
        _ = Task.Run(async () => await tab.DisposeAsync().ConfigureAwait(false));
        tab.Dispose();

        if (_tabs.Count > 0)
        {
            _editorTabs.Value = _tabs[^1];
            SyncActiveTabToResults();
        }
    }

    private void OpenProfilePicker()
    {
        ProfileLoadResult reloaded = _profileStore.Load();
        _profilesConfig = reloaded.Config;

        ConnectionProfile? chosen = ProfilePickerDialog.Show(_app, _profilesConfig.Profiles);
        if (chosen is not null)
        {
            ConnectProfile(chosen, promptPasswordIfMissing: true);
        }
    }

    private void ConnectProfile(ConnectionProfile profile, bool promptPasswordIfMissing)
    {
        string? passwordOverride = null;
        if (promptPasswordIfMissing && ProfileStore.ResolvePassword(profile) is null)
        {
            passwordOverride = PasswordPromptDialog.Show(_app, profile);
        }

        _activeProfile = profile;
        _activePasswordOverride = passwordOverride;

        foreach (QueryTabView tab in _tabs)
        {
            tab.AttachProfile(profile, passwordOverride);
        }

        UpdateHeaderBadge();
        SetStatus($"Connected profile '{profile.Name}' ({profile.Host}:{profile.Port}/{profile.Database}). Loading schema...");
        _ = RefreshSchemaAsync();
    }

    private void UpdateHeaderBadge()
    {
        if (_activeProfile is null)
        {
            _profileBadgeLabel.Text = " [DISCONNECTED] ";
            return;
        }

        string modeTag = _activeProfile.ReadOnly ? "READ-ONLY" : "RW";
        string colorTag = !string.IsNullOrWhiteSpace(_activeProfile.BadgeColor)
            ? _activeProfile.BadgeColor.ToUpperInvariant()
            : (_activeProfile.ReadOnly ? "RO" : "DEV");

        _profileBadgeLabel.Text = $" [{_activeProfile.Name} • {modeTag}] ";
        Title = $"mydb — {_activeProfile.Name} ({_activeProfile.Database}) [{modeTag}]";

        // Visually distinguish prod / red / read-only profiles with a high-contrast accent Scheme.
        bool isAlert = _activeProfile.ReadOnly ||
                       string.Equals(colorTag, "RED", StringComparison.OrdinalIgnoreCase);

        Color bg = isAlert ? Color.BrightRed : Color.Green;
        Color fg = isAlert ? Color.White : Color.Black;
        _profileBadgeLabel.SetScheme(new Scheme(new Terminal.Gui.Drawing.Attribute(fg, bg)));
    }

    private async Task RefreshSchemaAsync()
    {
        ConnectionProfile? profile = _activeProfile;
        if (profile is null)
        {
            SetStatus("No profile connected. Press Ctrl+P to select a profile.");
            return;
        }

        string? pw = _activePasswordOverride;
        SetStatus($"Refreshing schema for '{profile.Name}'...");

        try
        {
            SchemaSnapshot snapshot = await _introspector
                .IntrospectAsync(profile, pw)
                .ConfigureAwait(false);

            _schemaCache.Publish(profile.Name, snapshot);

            _app.Invoke(() =>
            {
                SchemaTreeBuilder builder = new(snapshot);
                _schemaTree.TreeBuilder = builder;
                _schemaTree.ClearObjects();
                IReadOnlyList<SchemaTreeNode> roots = builder.GetRootNodes();
                _schemaTree.AddObjects(roots);
                SchemaTreeNode? publicNode = roots.FirstOrDefault(r =>
                    string.Equals(r.SchemaName, "public", StringComparison.OrdinalIgnoreCase));
                if (publicNode is not null)
                {
                    _schemaTree.Expand(publicNode);
                }

                _schemaTree.RebuildTree();
                _schemaPane.Title = $"Schema ({snapshot.Tables.Count} objs) [F5]";
                SetStatus($"Schema ready: {snapshot.Schemas.Count} schema(s), {snapshot.Tables.Count} relation(s), {snapshot.ForeignKeys.Count} FK(s).");
            });
        }
        catch (Exception ex)
        {
            _app.Invoke(() => SetStatus($"Schema refresh failed: {ex.Message}"));
        }
    }

    private async Task ExecuteActiveTabAsync()
    {
        QueryTabView? tab = ActiveTab;
        if (tab is null)
        {
            return;
        }

        if (_activeProfile is null || tab.Session is null)
        {
            OpenProfilePicker();
            if (_activeProfile is null || tab.Session is null)
            {
                return;
            }
        }

        if (tab.IsRunning)
        {
            SetStatus("Query already running in this tab. Press Ctrl+K to cancel.");
            return;
        }

        string? sql = tab.GetExecutableSql();
        if (string.IsNullOrWhiteSpace(sql))
        {
            SetStatus("Nothing to execute at cursor.");
            return;
        }

        SqlSafetyAssessment safety = SqlSafetyClassifier.Classify(sql);
        if (safety.IsWrite && _activeProfile.ReadOnly)
        {
            MessageBox.ErrorQuery(
                _app,
                "Read-Only Profile",
                $"Blocked: Profile '{_activeProfile.Name}' is configured as readOnly.\n\n{safety.Reason}",
                "OK");
            SetStatus("Blocked write on read-only profile.");
            return;
        }

        if (safety.IsDestructive)
        {
            int? choice = MessageBox.Query(
                _app,
                "Confirm Destructive Query",
                $"{safety.Reason}\n\nProfile: {_activeProfile.Name} ({_activeProfile.Database})\n\nRun this statement anyway?",
                "Run Anyway",
                "Cancel");

            if (choice != 0)
            {
                SetStatus("Destructive query canceled.");
                return;
            }
        }

        tab.IsRunning = true;
        ConnectionProfile profile = _activeProfile;
        PostgresTabSession session = tab.Session;
        QueryExecutionOptions options = new(
            MaxRows: _settings.DefaultMaxRows,
            CommandTimeoutSeconds: _settings.CommandTimeoutSeconds,
            ReadOnly: profile.ReadOnly);

        SetStatus($"Running on '{profile.Name}'... (Ctrl+K to cancel)");

        try
        {
            QueryResult result = await session.ExecuteAsync(sql, options).ConfigureAwait(false);

            _historyStore.Append(new QueryHistoryEntry
            {
                Timestamp = DateTimeOffset.UtcNow,
                Profile = profile.Name,
                Database = profile.Database,
                Sql = sql.Trim(),
                ElapsedMs = result.ElapsedMs,
                Rows = result.Rows.Count,
                Ok = true,
            });
            _recentJoinPairs = LoadRecentJoinPairs();

            _app.Invoke(() =>
            {
                tab.IsRunning = false;
                tab.TableSource = new ResultTableSource(result);
                string trunc = result.WasTruncated ? $" (capped at {_settings.DefaultMaxRows})" : string.Empty;
                tab.StatusSummary = result.Columns.Count > 0
                    ? $"{result.Rows.Count} row(s) in {result.ElapsedMs} ms{trunc}"
                    : $"OK ({result.RecordsAffected ?? 0} affected) in {result.ElapsedMs} ms";

                if (ReferenceEquals(ActiveTab, tab))
                {
                    SyncActiveTabToResults();
                }

                SetStatus(tab.StatusSummary);
            });
        }
        catch (OperationCanceledException)
        {
            _app.Invoke(() =>
            {
                tab.IsRunning = false;
                tab.StatusSummary = "Query canceled";
                SetStatus("Query canceled.");
            });
        }
        catch (Exception ex)
        {
            _historyStore.Append(new QueryHistoryEntry
            {
                Timestamp = DateTimeOffset.UtcNow,
                Profile = profile.Name,
                Database = profile.Database,
                Sql = sql.Trim(),
                ElapsedMs = 0,
                Rows = 0,
                Ok = false,
                Error = ex.Message,
            });

            _app.Invoke(() =>
            {
                tab.IsRunning = false;
                tab.StatusSummary = $"Error: {ex.Message}";
                SetStatus($"SQL error: {ex.Message}");
                _inspectorText.Text = $"SQL Execution Error\n────────────────────\n{ex.Message}";
            });
        }
    }

    private void CancelActiveQuery()
    {
        QueryTabView? tab = ActiveTab;
        if (tab is { IsRunning: true, Session: not null })
        {
            tab.Session.CancelActiveQuery();
            SetStatus("Cancellation requested...");
        }
    }

    private void SyncActiveTabToResults()
    {
        QueryTabView? tab = ActiveTab;
        ResultTableSource source = tab?.TableSource ?? ResultTableSource.Empty;
        _resultsTable.Table = source;
        _resultsFrame.Title = $"Results — {tab?.StatusSummary ?? "Ready"} (F6: Sort | F7: Inspector)";
        UpdateInspectorForSelection();
    }

    private void UpdateInspectorForSelection()
    {
        ResultTableSource source = ActiveTab?.TableSource ?? ResultTableSource.Empty;
        System.Drawing.Point selected = _resultsTable.Value?.SelectedCell ?? new System.Drawing.Point(0, 0);
        _inspectorText.Text = CellInspectorFormatter.FormatCellAndRecord(source, selected.Y, selected.X);
    }

    private void SortCurrentColumn()
    {
        QueryTabView? tab = ActiveTab;
        if (tab is null || tab.TableSource.Columns == 0)
        {
            return;
        }

        System.Drawing.Point selected = _resultsTable.Value?.SelectedCell ?? new System.Drawing.Point(0, 0);
        int col = Math.Clamp(selected.X, 0, tab.TableSource.Columns - 1);
        tab.TableSource.ToggleSort(col);
        _resultsTable.Table = tab.TableSource;
        _resultsTable.SetNeedsDraw();
        UpdateInspectorForSelection();
        SetStatus($"Sorted by '{tab.TableSource.Result.Columns[col].Name}' ({tab.TableSource.SortDirection}).");
    }

    private void OnSchemaNodeActivated(object? sender, CommandEventArgs args)
    {
        SchemaTreeNode? node = _schemaTree.SelectedObject;
        QueryTabView? tab = ActiveTab;
        if (node is null || tab is null)
        {
            return;
        }

        switch (node.Kind)
        {
            case SchemaNodeKind.Table or SchemaNodeKind.View when node.Table is TableInfo tbl:
                string refName = tbl.Schema.Equals("public", StringComparison.OrdinalIgnoreCase)
                    ? tbl.Name
                    : tbl.FullName;
                tab.InsertTextAtCaret($"SELECT * FROM {refName} LIMIT 100;\n");
                tab.Editor.SetFocus();
                args.Handled = true;
                break;

            case SchemaNodeKind.Column when node.Column is ColumnInfo col:
                tab.InsertTextAtCaret(col.Name);
                tab.Editor.SetFocus();
                args.Handled = true;
                break;
        }
    }

    private void ToggleSchemaPane()
    {
        _schemaVisible = !_schemaVisible;
        _schemaPane.Visible = _schemaVisible;
        _rightContainer.X = _schemaVisible ? Pos.Right(_schemaPane) : 0;
        SetNeedsLayout();
    }

    private void ToggleInspectorPane()
    {
        _inspectorVisible = !_inspectorVisible;
        _inspectorFrame.Visible = _inspectorVisible;
        _resultsTable.Width = _inspectorVisible ? Dim.Percent(58) : Dim.Fill();
        UpdateInspectorForSelection();
        SetNeedsLayout();
    }

    private void OpenFindReplace()
    {
        QueryTabView? tab = ActiveTab;
        if (tab is null)
        {
            return;
        }

        FindReplaceDialog dlg = new(tab.Editor, true);
        _app.Run(dlg);
        dlg.Dispose();
    }

    private void OpenHistoryModal()
    {
        string? sql = HistorySearchDialog.Show(_app, _historyStore, _activeProfile?.Name);
        if (!string.IsNullOrWhiteSpace(sql) && ActiveTab is QueryTabView tab)
        {
            tab.Editor.Text = sql;
            tab.Editor.CaretOffset = tab.Editor.Document?.TextLength ?? sql.Length;
            tab.Editor.SetFocus();
            SetStatus("Loaded query from history.");
        }
    }

    private void OpenExportModal()
    {
        QueryTabView? tab = ActiveTab;
        if (tab is null || tab.TableSource.Columns == 0)
        {
            SetStatus("No results in active tab to export.");
            return;
        }

        (_, string? msg) = ExportResultsDialog.Show(_app, tab.TableSource.Result);
        if (!string.IsNullOrEmpty(msg))
        {
            SetStatus(msg);
        }
    }

    private void OpenInExternalEditor()
    {
        QueryTabView? tab = ActiveTab;
        if (tab is null)
        {
            return;
        }

        string currentSql = tab.Editor.Text ?? string.Empty;
        (bool ok, string updated, string? error) = ExternalEditorHelper.EditInExternalEditor(currentSql);
        if (ok)
        {
            tab.Editor.Text = updated;
            int maxOffset = tab.Editor.Document?.TextLength ?? updated.Length;
            tab.Editor.CaretOffset = Math.Min(tab.Editor.CaretOffset, maxOffset);
            SetStatus("Synced buffer from external $EDITOR.");
        }
        else if (!string.IsNullOrEmpty(error))
        {
            SetStatus(error);
        }

        _app.LayoutAndDraw(true);
    }

    private void ToggleTheme()
    {
        string next = _settings.Theme.Equals("dark", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
        _settings = _settings with { Theme = next };
        ApplyTheme(next);
        _settingsStore.Save(_settings);
        SetStatus($"Switched theme to '{next}'.");
    }

    private static void ApplyTheme(string theme)
    {
        IList<string> themes = ThemeManager.GetThemeNames();
        string desired = theme.Equals("light", StringComparison.OrdinalIgnoreCase) ? "Light" : "Dark";
        string? match = themes.FirstOrDefault(t => t.Equals(desired, StringComparison.OrdinalIgnoreCase))
                     ?? themes.FirstOrDefault(t => t.Equals("Default", StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrEmpty(match))
        {
            ThemeManager.Theme = match;
        }
    }

    private IReadOnlyDictionary<(string TableA, string TableB), int>? LoadRecentJoinPairs()
    {
        IReadOnlyList<QueryHistoryEntry> entries = _historyStore.ReadRecent(200);
        return entries.Count > 0
            ? SqlScopeAnalyzer.ExtractJoinedTablePairs(entries.Select(static e => e.Sql))
            : null;
    }

    private void SetStatus(string text)
    {
        _statusInfoLabel.Text = text;
        _statusInfoLabel.SetNeedsDraw();
    }

    private void RequestQuit()
    {
        _app.RequestStop(this);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            List<QueryTabView> tabsCopy = [.. _tabs];
            PostgresQueryExecutor executor = _pooledExecutor;
            _ = Task.Run(async () =>
            {
                foreach (QueryTabView tab in tabsCopy)
                {
                    await tab.DisposeAsync().ConfigureAwait(false);
                }

                await executor.DisposeAsync().ConfigureAwait(false);
            });
        }

        base.Dispose(disposing);
    }
}
