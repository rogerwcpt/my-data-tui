using MyDb.Completion;
using MyDb.Completion.Lsp;
using MyDb.Core.Config;
using MyDb.Core.Export;
using MyDb.Core.History;
using MyDb.Core.Models;
using MyDb.Core.Providers;
using MyDb.Core.Safety;
using MyDb.Postgres;
using MyDb.Schema;
using MyDb.Sqlite;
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
/// Collapsible Schema Explorer with live '/' filter (left), Multi-tab SQL Editor (top-right),
/// Virtualized Results Grid + Toggleable Vertical Cell Inspector (bottom-right).
/// </summary>
public sealed class MainWindow : Window
{
    private const string WelcomeSql =
        "-- Write PostgreSQL SQL here. Press Ctrl+Space for FK-aware JOIN completion.\n" +
        "-- Press Ctrl+Enter or F9 to execute the statement at caret.\n" +
        "SELECT 1 AS hello;\n";

    private readonly IApplication _app;
    private readonly ProfileStore _profileStore;
    private readonly SettingsStore _settingsStore;
    private readonly HistoryStore _historyStore;
    private readonly WorkspaceStore _workspaceStore;
    private readonly SavedQueryStore _savedQueryStore;
    private readonly DatabaseProviderRegistry _providers;
    private readonly SchemaCache _schemaCache = new();
    private readonly SqlEditorCompletionProvider _completionProvider;
    private readonly Dictionary<string, Dictionary<string, IReadOnlyList<string>>> _observedJsonPathsByProfile = new(StringComparer.OrdinalIgnoreCase);

    private PostgresLanguageServerClient? _lspClient;
    private CancellationTokenSource? _lspDebounceCts;

    private AppSettings _settings;
    private ProfilesConfig _profilesConfig;
    private ConnectionProfile? _activeProfile;
    private string? _activePasswordOverride;
    private readonly Dictionary<string, string> _sessionPasswords = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<(string TableA, string TableB), int>? _recentJoinPairs;
    private SchemaSnapshot _currentSnapshot = SchemaSnapshot.Empty;

    private readonly View _headerBar;
    private readonly Label _profileBadgeLabel;
    private readonly Label _txBadgeLabel;
    private readonly Label _statusInfoLabel;

    private readonly FrameView _schemaPane;
    private readonly TextField _schemaFilterField;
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
        _workspaceStore = new WorkspaceStore(configDirectory);
        _savedQueryStore = new SavedQueryStore(configDirectory);
        _providers = new DatabaseProviderRegistry([new PostgresDatabaseProvider(), new SqliteDatabaseProvider()]);

        _settings = _settingsStore.Load();
        WorkspaceState savedWorkspace = _workspaceStore.Load();
        _schemaVisible = savedWorkspace.SchemaVisible;
        _inspectorVisible = savedWorkspace.Tabs.Count > 0 ? savedWorkspace.InspectorVisible : _settings.InspectorVisible;

        ProfileLoadResult loadResult = _profileStore.Load();
        _profilesConfig = loadResult.Config;
        _recentJoinPairs = LoadRecentJoinPairs();

        _completionProvider = new SqlEditorCompletionProvider(
            snapshotProvider: () => _activeProfile is not null
                ? _schemaCache.GetOrEmpty(_activeProfile.Name)
                : SchemaSnapshot.Empty,
            historyPairsProvider: () => _recentJoinPairs,
            autoTriggerEnabled: () => _settings.AutoTriggerCompletion,
            dialectProvider: () => _activeProfile?.Dialect.ToString().ToLowerInvariant() ?? "postgres",
            observedJsonPathsProvider: () => _activeProfile is not null &&
                _observedJsonPathsByProfile.TryGetValue(_activeProfile.Name, out Dictionary<string, IReadOnlyList<string>>? map)
                ? map
                : null);

        Title = "mydb — Multi-Dialect SQL TUI";
        X = 0;
        Y = 0;
        Width = Dim.Fill();
        Height = Dim.Fill();

        ApplyTheme(_settings.Theme);

        // Top persistent header / connection & transaction badge bar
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

        _txBadgeLabel = new Label
        {
            X = Pos.Right(_profileBadgeLabel),
            Y = 0,
            Width = Dim.Auto(),
            Height = 1,
            Text = string.Empty,
            Visible = false,
        };

        _statusInfoLabel = new Label
        {
            X = Pos.Right(_txBadgeLabel) + 1,
            Y = 0,
            Width = Dim.Fill(),
            Height = 1,
            Text = "Press Ctrl+P to connect to a PostgreSQL profile",
        };

        _headerBar.Add(_profileBadgeLabel, _txBadgeLabel, _statusInfoLabel);

        // Left pane: Collapsible Schema Explorer with '/' incremental filter bar
        _schemaPane = new FrameView
        {
            Title = "Schema (F5 | /: Filter | F10: Actions)",
            X = 0,
            Y = 1,
            Width = Dim.Percent(24),
            Height = Dim.Fill(1),
            Visible = _schemaVisible,
            CanFocus = true,
        };

        Label filterLbl = new()
        {
            Text = "/",
            X = 0,
            Y = 0,
            Width = 1,
            Height = 1,
        };

        _schemaFilterField = new TextField
        {
            X = 1,
            Y = 0,
            Width = Dim.Fill(),
            Height = 1,
            CanFocus = true,
        };

        _schemaTree = new TreeView<SchemaTreeNode>
        {
            X = 0,
            Y = 1,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            CanFocus = true,
        };

        _schemaFilterField.TextChanged += (_, _) => RebuildSchemaTree();
        _schemaFilterField.KeyDown += (_, key) =>
        {
            if (key == Key.Enter || key == Key.CursorDown)
            {
                key.Handled = true;
                _schemaTree.SetFocus();
            }
            else if (key == Key.Esc)
            {
                key.Handled = true;
                _schemaFilterField.Text = string.Empty;
                _schemaTree.SetFocus();
            }
        };

        _schemaTree.Accepting += OnSchemaNodeActivated;
        _schemaTree.KeyDown += (_, key) =>
        {
            if (key.AsRune.Value == '/')
            {
                key.Handled = true;
                _schemaFilterField.SetFocus();
            }
            else if (key == Key.F10)
            {
                key.Handled = true;
                OpenSchemaActionsModal();
            }
        };
        _schemaPane.Add(filterLbl, _schemaFilterField, _schemaTree);

        // Right container: Top Editor + Bottom Results/Inspector
        _rightContainer = new View
        {
            X = _schemaVisible ? Pos.Right(_schemaPane) : 0,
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
            Title = "Results (F6: Sort | F7: Inspector | Ctrl+Y: Copy | Ctrl+E: Export)",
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
            Width = _inspectorVisible ? Dim.Percent(58) : Dim.Fill(),
            Height = Dim.Fill(),
            NullSymbol = "NULL",
            FullRowSelect = false,
            CanFocus = true,
            Table = ResultTableSource.Empty,
        };
        _resultsTable.ValueChanged += (_, _) => UpdateInspectorForSelection();
        _resultsTable.KeyDown += (_, key) =>
        {
            if (key == Key.C.WithCtrl)
            {
                key.Handled = true;
                QuickCopySelectedCell();
            }
        };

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

        // Bottom StatusBar with compact single labels so all shortcuts fit on one row
        _statusBar = new StatusBar(
        [
            new Shortcut(Key.F9, "Run", () => _ = ExecuteActiveTabAsync()),
            new Shortcut(Key.K.WithCtrl, "Cancel", CancelActiveQuery),
            new Shortcut(Key.F5, "Schema", () => _ = RefreshSchemaAsync()),
            new Shortcut(Key.B.WithCtrl, "Tree", ToggleSchemaPane),
            new Shortcut(Key.F7, "Inspect", ToggleInspectorPane),
            new Shortcut(Key.Y.WithCtrl, "Copy", OpenCopyModal),
            new Shortcut(Key.R.WithCtrl, "History", OpenHistoryModal),
            new Shortcut(Key.E.WithCtrl, "Export", OpenExportModal),
            new Shortcut(Key.P.WithCtrl, "Profile", OpenProfilePicker),
            new Shortcut(Key.Q.WithCtrl, "Quit", RequestQuit),
        ])
        {
            Y = Pos.AnchorEnd(1),
        };

        Add(_headerBar, _schemaPane, _rightContainer, _statusBar);

        // Restore saved workspace tabs (or open initial starter tab)
        RestoreSavedTabs(savedWorkspace);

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

        // Auto-connect to requested CLI profile, last saved workspace profile, or defaultProfile
        string? targetProfileName = !string.IsNullOrWhiteSpace(initialProfileName)
            ? initialProfileName
            : savedWorkspace.LastProfileName;

        ConnectionProfile? initialProfile = ProfileStore.ResolveProfile(_profilesConfig, targetProfileName)
            ?? ProfileStore.ResolveProfile(_profilesConfig, requestedName: null);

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

    private void RestoreSavedTabs(WorkspaceState saved)
    {
        if (saved.Tabs.Count == 0)
        {
            AddNewTab(WelcomeSql);
            return;
        }

        foreach (SavedQueryTab item in saved.Tabs)
        {
            QueryTabView tab = AddNewTab(item.Sql, customTitle: item.Title, persist: false);
            int maxOffset = tab.Editor.Document?.TextLength ?? item.Sql.Length;
            tab.Editor.CaretOffset = Math.Clamp(item.CaretOffset, 0, maxOffset);
        }

        int activeIdx = Math.Clamp(saved.ActiveTabIndex, 0, _tabs.Count - 1);
        _editorTabs.Value = _tabs[activeIdx];
        SyncActiveTabToResults();
    }

    private void SaveWorkspaceState()
    {
        try
        {
            int activeIdx = ActiveTab is QueryTabView current ? Math.Max(0, _tabs.IndexOf(current)) : 0;
            List<SavedQueryTab> savedTabs = _tabs.Select(t => new SavedQueryTab
            {
                Title = t.Title ?? "Query",
                Sql = t.Editor.Text ?? string.Empty,
                CaretOffset = t.Editor.CaretOffset,
            }).ToList();

            _workspaceStore.Save(new WorkspaceState
            {
                LastProfileName = _activeProfile?.Name,
                ActiveTabIndex = activeIdx,
                SchemaVisible = _schemaVisible,
                InspectorVisible = _inspectorVisible,
                Tabs = savedTabs,
            });
        }
        catch (IOException)
        {
            // Never crash UI on best-effort workspace persistence failure.
        }
    }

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
            return;
        }

        if (key == Key.F10)
        {
            key.Handled = true;
            OpenSchemaActionsModal();
            return;
        }

        if (key == Key.F11)
        {
            key.Handled = true;
            _ = ExplainActiveTabAsync(analyze: false);
            return;
        }

        if (key == Key.E.WithAlt)
        {
            key.Handled = true;
            _ = ExplainActiveTabAsync(analyze: true);
            return;
        }

        if (key == Key.N.WithCtrl)
        {
            key.Handled = true;
            _ = FetchNextPageAsync();
            return;
        }

        if (key == Key.C.WithAlt)
        {
            key.Handled = true;
            _ = RunTransactionActionAsync(commit: true);
            return;
        }

        if (key == Key.R.WithAlt)
        {
            key.Handled = true;
            _ = RunTransactionActionAsync(commit: false);
            return;
        }

        if (key == Key.L.WithCtrl)
        {
            key.Handled = true;
            OpenSavedQueriesModal();
            return;
        }

        if (key == Key.S.WithCtrl)
        {
            key.Handled = true;
            SaveActiveQueryModal();
        }
    }

    private QueryTabView AddNewTab(string? initialSql = null, string? customTitle = null, bool persist = true)
    {
        _tabCounter++;
        string title = string.IsNullOrWhiteSpace(customTitle) ? $"Query {_tabCounter}" : customTitle;
        string docUri = $"inmemory://mydb/tab-{_tabCounter}.sql";
        ITabSession? session = _activeProfile is not null
            ? _providers.CreateTabSession(_activeProfile, _activePasswordOverride)
            : null;
        QueryTabView tab = new(
            title: title,
            documentUri: docUri,
            completionProvider: _completionProvider,
            session: session,
            initialSql: initialSql);

        tab.Editor.KeyUp += (_, _) => OnEditorCaretOrTextActivity(tab, textChanged: false);
        tab.Editor.TextChanged += (_, _) => OnEditorCaretOrTextActivity(tab, textChanged: true);

        _tabs.Add(tab);
        _editorTabs.Add(tab);
        _editorTabs.Value = tab;
        tab.Editor.SetFocus();
        SyncActiveTabToResults();

        if (persist)
        {
            SaveWorkspaceState();
        }

        return tab;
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

        SaveWorkspaceState();
    }

    private void OpenProfilePicker()
    {
        ProfileLoadResult reloaded = _profileStore.Load();
        _profilesConfig = reloaded.Config;

        ProfilePickerOutcome outcome = ProfilePickerDialog.Show(
            _app,
            _profileStore,
            _profilesConfig,
            _providers,
            _sessionPasswords);
        _profilesConfig = outcome.UpdatedConfig;

        if (outcome.SelectedProfile is not null)
        {
            ConnectProfile(
                outcome.SelectedProfile,
                promptPasswordIfMissing: true,
                explicitPassword: outcome.PasswordOverride);
        }
    }

    private void ConnectProfile(
        ConnectionProfile profile,
        bool promptPasswordIfMissing,
        string? explicitPassword = null)
    {
        IDatabaseProvider provider = _providers.GetProvider(profile);
        string? passwordOverride = null;
        if (!provider.RequiresPassword)
        {
            passwordOverride = null;
        }
        else if (!string.IsNullOrEmpty(explicitPassword))
        {
            passwordOverride = explicitPassword;
            _sessionPasswords[profile.Name] = explicitPassword;
        }
        else if (_sessionPasswords.TryGetValue(profile.Name, out string? cachedPassword))
        {
            passwordOverride = cachedPassword;
        }
        else if (promptPasswordIfMissing &&
                 ProfileStore.ResolvePassword(profile) is null &&
                 !PgPassStore.HasEntry(profile))
        {
            PasswordPromptOutcome? prompt = PasswordPromptDialog.Show(_app, profile);
            if (prompt is null)
            {
                SetStatus($"Canceled connecting to '{profile.Name}'.");
                return;
            }

            passwordOverride = prompt.Password;
            if (!string.IsNullOrEmpty(passwordOverride))
            {
                _sessionPasswords[profile.Name] = passwordOverride;
                if (prompt.RememberInPgPass)
                {
                    TryRememberInPgPass(profile, passwordOverride);
                }
            }
        }

        _activeProfile = profile;
        _activePasswordOverride = passwordOverride;

        foreach (QueryTabView tab in _tabs)
        {
            tab.AttachProfile(profile, _providers, passwordOverride);
        }

        UpdateHeaderBadge();
        SaveWorkspaceState();
        string endpoint = profile.Dialect == DatabaseDialect.Sqlite
            ? $"SQLite: {profile.Database}"
            : $"{profile.Host}:{profile.Port}/{profile.Database}";
        SetStatus($"Connected profile '{profile.Name}' ({endpoint}). Loading schema...");
        _ = RefreshSchemaAsync();

        if (_settings.EnableLanguageServer && profile.Dialect == DatabaseDialect.Postgres)
        {
            _ = EnsureLanguageServerStartedAsync();
        }
    }

    private void TryRememberInPgPass(ConnectionProfile profile, string password)
    {
        try
        {
            PgPassStore.Upsert(profile, password);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus($"Connected (could not save to ~/.pgpass: {ex.Message}).");
        }
    }

    private static bool IsPasswordAuthError(Exception ex)
    {
        string msg = ex.Message;
        return msg.Contains("No password has been provided", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("password authentication failed", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("28P01", StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateHeaderBadge()
    {
        if (_activeProfile is null)
        {
            _profileBadgeLabel.Text = " [DISCONNECTED] ";
            return;
        }

        string modeTag = _activeProfile.ReadOnly ? "READ-ONLY" : "RW";
        string dialectTag = _activeProfile.Dialect == DatabaseDialect.Sqlite ? "SQLite" : "PG";
        string colorTag = !string.IsNullOrWhiteSpace(_activeProfile.BadgeColor)
            ? _activeProfile.BadgeColor.ToUpperInvariant()
            : (_activeProfile.ReadOnly ? "RO" : "DEV");

        _profileBadgeLabel.Text = $" [{_activeProfile.Name} • {dialectTag} • {modeTag}] ";
        Title = $"mydb — {_activeProfile.Name} ({_activeProfile.Database}) [{dialectTag} • {modeTag}]";

        bool isAlert = _activeProfile.ReadOnly ||
                       string.Equals(colorTag, "RED", StringComparison.OrdinalIgnoreCase);

        Color bg = isAlert ? Color.BrightRed : Color.Green;
        Color fg = isAlert ? Color.White : Color.Black;
        _profileBadgeLabel.SetScheme(new Scheme(new Terminal.Gui.Drawing.Attribute(fg, bg)));
    }

    private async Task RefreshSchemaAsync(bool allowPasswordRetry = true)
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
            SchemaSnapshot snapshot = await _providers
                .IntrospectAsync(profile, pw)
                .ConfigureAwait(false);

            _schemaCache.Publish(profile.Name, snapshot);

            _app.Invoke(() =>
            {
                _currentSnapshot = snapshot;
                RebuildSchemaTree();
                _schemaPane.Title = $"Schema ({snapshot.Tables.Count} objs) [F5 | /]";
                SetStatus($"Schema ready: {snapshot.Schemas.Count} schema(s), {snapshot.Tables.Count} relation(s), {snapshot.ForeignKeys.Count} FK(s).");
            });
        }
        catch (Exception ex)
        {
            _app.Invoke(() =>
            {
                if (allowPasswordRetry &&
                    ReferenceEquals(_activeProfile, profile) &&
                    IsPasswordAuthError(ex))
                {
                    string subtitle = $"Authentication required for {profile.Username}@{profile.Host}:{profile.Port}/{profile.Database}.";
                    PasswordPromptOutcome? retry = PasswordPromptDialog.Show(_app, profile, subtitle);
                    if (retry is not null && !string.IsNullOrEmpty(retry.Password))
                    {
                        _activePasswordOverride = retry.Password;
                        _sessionPasswords[profile.Name] = retry.Password;
                        if (retry.RememberInPgPass)
                        {
                            TryRememberInPgPass(profile, retry.Password);
                        }

                        foreach (QueryTabView tab in _tabs)
                        {
                            tab.AttachProfile(profile, _providers, retry.Password);
                        }

                        _ = RefreshSchemaAsync(allowPasswordRetry: false);
                        return;
                    }
                }

                SetStatus($"Schema refresh failed: {ex.Message}");
            });
        }
    }

    private void RebuildSchemaTree()
    {
        string? filter = _schemaFilterField.Text;
        SchemaTreeBuilder builder = new(_currentSnapshot, filter);
        _schemaTree.TreeBuilder = builder;
        _schemaTree.ClearObjects();

        IReadOnlyList<SchemaTreeNode> roots = builder.GetRootNodes();
        _schemaTree.AddObjects(roots);

        if (builder.HasActiveFilter)
        {
            foreach (SchemaTreeNode root in roots)
            {
                _schemaTree.Expand(root);
                foreach (SchemaTreeNode tblNode in builder.GetChildren(root))
                {
                    if (tblNode.Table is not null &&
                        !tblNode.Table.Name.Contains(filter!, StringComparison.OrdinalIgnoreCase))
                    {
                        _schemaTree.Expand(tblNode);
                    }
                }
            }
        }
        else
        {
            SchemaTreeNode? defaultNode = roots.FirstOrDefault(r =>
                r.SchemaName is not null && SchemaSnapshot.IsDefaultSchema(r.SchemaName));
            if (defaultNode is not null)
            {
                _schemaTree.Expand(defaultNode);
            }
        }

        _schemaTree.RebuildTree();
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

        SaveWorkspaceState();
        tab.IsRunning = true;
        tab.LastExecutedSql = sql;
        ConnectionProfile profile = _activeProfile;
        ITabSession session = tab.Session;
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
            ObserveJsonPathsFromResult(profile.Name, result);

            _app.Invoke(() =>
            {
                tab.IsRunning = false;
                tab.TableSource = new ResultTableSource(result);
                string more = result.WasTruncated ? " (+more: Ctrl+N)" : string.Empty;
                tab.StatusSummary = result.Columns.Count > 0
                    ? $"{result.Rows.Count} row(s) in {result.ElapsedMs} ms{more}"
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
                UpdateTransactionBadge();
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
                UpdateTransactionBadge();
                SetStatus($"SQL error: {ex.Message}");
                _inspectorText.Text = $"SQL Execution Error\n────────────────────\n{ex.Message}";
            });
        }
    }

    private async Task FetchNextPageAsync()
    {
        QueryTabView? tab = ActiveTab;
        if (tab?.Session is null || tab.IsRunning)
        {
            return;
        }

        if (!tab.Session.HasMoreRows)
        {
            SetStatus("No additional pages available for the active result set.");
            return;
        }

        tab.IsRunning = true;
        int pageSize = _settings.DefaultMaxRows;
        SetStatus($"Fetching next {pageSize} row(s)...");

        try
        {
            QueryResult page = await tab.Session.FetchNextPageAsync(pageSize).ConfigureAwait(false);
            _app.Invoke(() =>
            {
                tab.IsRunning = false;
                tab.TableSource.AppendPage(page);
                string more = page.WasTruncated ? " (+more: Ctrl+N)" : " (all rows loaded)";
                tab.StatusSummary = $"{tab.TableSource.Rows} row(s) loaded (+{page.Rows.Count} in {page.ElapsedMs} ms){more}";
                if (ReferenceEquals(ActiveTab, tab))
                {
                    SyncActiveTabToResults();
                    _resultsTable.SetNeedsDraw();
                }

                SetStatus(tab.StatusSummary);
            });
        }
        catch (Exception ex)
        {
            _app.Invoke(() =>
            {
                tab.IsRunning = false;
                UpdateTransactionBadge();
                SetStatus($"Fetch next page failed: {ex.Message}");
            });
        }
    }

    private async Task ExplainActiveTabAsync(bool analyze)
    {
        QueryTabView? tab = ActiveTab;
        if (tab is null || tab.IsRunning)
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

        string? sql = tab.GetExecutableSql();
        if (string.IsNullOrWhiteSpace(sql))
        {
            SetStatus("No SQL statement at caret to explain.");
            return;
        }

        if (analyze)
        {
            SqlSafetyAssessment safety = SqlSafetyClassifier.Classify(sql);
            if (safety.IsWrite && _activeProfile.ReadOnly)
            {
                MessageBox.ErrorQuery(_app, "Read-Only Profile", "EXPLAIN ANALYZE on a write statement is blocked on read-only profiles.", "OK");
                return;
            }

            if (safety.IsDestructive)
            {
                int? choice = MessageBox.Query(
                    _app,
                    "Confirm EXPLAIN ANALYZE",
                    $"EXPLAIN ANALYZE will actually execute this destructive statement:\n{safety.Reason}\n\nProceed?",
                    "Run Anyway",
                    "Cancel");

                if (choice != 0)
                {
                    return;
                }
            }
        }

        tab.IsRunning = true;
        SetStatus(analyze ? "Running EXPLAIN (ANALYZE, BUFFERS)..." : "Running EXPLAIN...");

        try
        {
            MyDb.Core.Explain.ExplainPlanResult plan = await tab.Session
                .ExplainAsync(sql, analyze: analyze, commandTimeoutSeconds: _settings.CommandTimeoutSeconds)
                .ConfigureAwait(false);

            _app.Invoke(() =>
            {
                tab.IsRunning = false;
                UpdateTransactionBadge();
                string? msg = ExplainPlanDialog.Show(_app, plan, analyzed: analyze);
                SetStatus(msg ?? "EXPLAIN plan closed.");
            });
        }
        catch (Exception ex)
        {
            _app.Invoke(() =>
            {
                tab.IsRunning = false;
                UpdateTransactionBadge();
                SetStatus($"EXPLAIN failed: {ex.Message}");
            });
        }
    }

    private async Task RunTransactionActionAsync(bool commit)
    {
        QueryTabView? tab = ActiveTab;
        if (tab?.Session is null || tab.IsRunning)
        {
            return;
        }

        SessionTransactionState txState = tab.Session.TransactionState;
        if (txState is SessionTransactionState.Idle or SessionTransactionState.Disconnected)
        {
            SetStatus("Active tab is not currently in an open transaction.");
            return;
        }

        tab.IsRunning = true;
        SetStatus(commit ? "Committing transaction..." : "Rolling back transaction...");

        try
        {
            if (commit)
            {
                await tab.Session.CommitAsync().ConfigureAwait(false);
            }
            else
            {
                await tab.Session.RollbackAsync().ConfigureAwait(false);
            }

            _app.Invoke(() =>
            {
                tab.IsRunning = false;
                UpdateTransactionBadge();
                SetStatus(commit ? "Transaction committed." : "Transaction rolled back.");
            });
        }
        catch (Exception ex)
        {
            _app.Invoke(() =>
            {
                tab.IsRunning = false;
                UpdateTransactionBadge();
                SetStatus($"Transaction error: {ex.Message}");
            });
        }
    }

    private void OpenSavedQueriesModal()
    {
        SavedQueryOpenOutcome? opened = SavedQueriesDialog.ShowOpenDialog(_app, _savedQueryStore);
        if (opened is null)
        {
            return;
        }

        if (opened.OpenInNewTab || ActiveTab is null)
        {
            AddNewTab(opened.Sql, customTitle: opened.File.Name);
        }
        else
        {
            ActiveTab.Editor.Text = opened.Sql;
            ActiveTab.Title = opened.File.Name;
            ActiveTab.Editor.CaretOffset = 0;
            ActiveTab.Editor.SetFocus();
            SaveWorkspaceState();
        }

        SetStatus($"Loaded saved query '{opened.File.RelativePath}'.");
    }

    private void SaveActiveQueryModal()
    {
        QueryTabView? tab = ActiveTab;
        if (tab is null)
        {
            return;
        }

        string sql = tab.Editor.Text ?? string.Empty;
        string suggested = string.IsNullOrWhiteSpace(tab.Title) || tab.Title.StartsWith("Query ", StringComparison.OrdinalIgnoreCase)
            ? "query"
            : tab.Title;

        (SavedQueryFile? saved, string? error) = SavedQueriesDialog.ShowSaveDialog(_app, _savedQueryStore, sql, suggested);
        if (saved is not null)
        {
            tab.Title = saved.Name;
            SaveWorkspaceState();
            SetStatus($"Saved query to {saved.RelativePath}.");
        }
        else if (!string.IsNullOrEmpty(error))
        {
            SetStatus($"Save failed: {error}");
        }
    }

    private void UpdateTransactionBadge()
    {
        SessionTransactionState state = ActiveTab?.Session?.TransactionState ?? SessionTransactionState.Disconnected;
        switch (state)
        {
            case SessionTransactionState.InTransaction:
                _txBadgeLabel.Text = " [IN TX • Alt+C/Alt+R] ";
                _txBadgeLabel.SetScheme(new Scheme(new Terminal.Gui.Drawing.Attribute(Color.Black, Color.BrightYellow)));
                _txBadgeLabel.Visible = true;
                break;

            case SessionTransactionState.Aborted:
                _txBadgeLabel.Text = " [TX ABORTED • Alt+R] ";
                _txBadgeLabel.SetScheme(new Scheme(new Terminal.Gui.Drawing.Attribute(Color.White, Color.BrightRed)));
                _txBadgeLabel.Visible = true;
                break;

            default:
                _txBadgeLabel.Text = string.Empty;
                _txBadgeLabel.Visible = false;
                break;
        }

        _headerBar.SetNeedsLayout();
        _headerBar.SetNeedsDraw();
    }

    private void CancelActiveQuery()
    {
        QueryTabView? tab = ActiveTab;
        if (tab is { IsRunning: true })
        {
            try
            {
                tab.ActiveExportCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            tab.Session?.CancelActiveQuery();
            SetStatus("Cancellation requested...");
        }
    }

    private void SyncActiveTabToResults()
    {
        QueryTabView? tab = ActiveTab;
        ResultTableSource source = tab?.TableSource ?? ResultTableSource.Empty;
        _resultsTable.Table = source;
        string moreHint = tab?.Session?.HasMoreRows == true ? " | Ctrl+N: Next Page" : string.Empty;
        _resultsFrame.Title = $"Results — {tab?.StatusSummary ?? "Ready"} (F6: Sort | F7: Inspector | Ctrl+Y: Copy{moreHint})";
        UpdateTransactionBadge();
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

    private void QuickCopySelectedCell()
    {
        QueryTabView? tab = ActiveTab;
        if (tab is null || tab.TableSource.Columns == 0 || tab.TableSource.Rows == 0)
        {
            SetStatus("No cell selected to copy.");
            return;
        }

        System.Drawing.Point selected = _resultsTable.Value?.SelectedCell ?? new System.Drawing.Point(0, 0);
        string?[]? row = tab.TableSource.GetRawRow(selected.Y);
        if (row is null)
        {
            return;
        }

        string text = ResultClipboardFormatter.FormatCell(tab.TableSource.Result.Columns, row, selected.X);
        bool ok = _app.Clipboard?.TrySetClipboardData(text) ?? false;
        SetStatus(ok
            ? $"Copied cell value ({text.Length} chars) to clipboard."
            : "Clipboard unavailable in this terminal.");
    }

    private void OpenCopyModal()
    {
        QueryTabView? tab = ActiveTab;
        if (tab is null || tab.TableSource.Columns == 0 || tab.TableSource.Rows == 0)
        {
            SetStatus("No query results in active tab to copy.");
            return;
        }

        System.Drawing.Point selected = _resultsTable.Value?.SelectedCell ?? new System.Drawing.Point(0, 0);
        (_, string? message) = CopyResultsDialog.Show(
            _app,
            tab.TableSource,
            selected.Y,
            selected.X,
            tab.LastExecutedSql ?? tab.GetExecutableSql());

        if (!string.IsNullOrEmpty(message))
        {
            SetStatus(message);
        }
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
                tab.InsertTextAtCaret(DdlSummaryFormatter.GenerateSelectQuery(tbl, 100));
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

    private void OpenSchemaActionsModal()
    {
        SchemaTreeNode? node = _schemaTree.SelectedObject;
        if (node is null)
        {
            SetStatus("Select a table, view, or column in Schema Explorer (F2) first.");
            return;
        }

        SchemaQuickAction action = SchemaActionDialog.Show(_app, node);
        if (action == SchemaQuickAction.None)
        {
            return;
        }

        switch (action)
        {
            case SchemaQuickAction.GenerateSelect when node.Table is TableInfo tbl && ActiveTab is QueryTabView tab:
                tab.InsertTextAtCaret(DdlSummaryFormatter.GenerateSelectQuery(tbl, 100));
                tab.Editor.SetFocus();
                SetStatus($"Generated SELECT query for {tbl.FullName}.");
                break;

            case SchemaQuickAction.InspectDdlSummary when node.Table is TableInfo ddlTbl:
                string ddl = DdlSummaryFormatter.FormatTableDdl(_currentSnapshot, ddlTbl);
                AddNewTab(ddl, customTitle: $"DDL: {ddlTbl.Name}");
                SetStatus($"Opened DDL summary for {ddlTbl.FullName}.");
                break;

            case SchemaQuickAction.CopyQualifiedName:
                string qualified = node.Kind switch
                {
                    SchemaNodeKind.Column when node.Table is not null && node.Column is not null => $"{node.Table.Name}.{node.Column.Name}",
                    SchemaNodeKind.Table or SchemaNodeKind.View when node.Table is not null => node.Table.FullName,
                    _ => node.SchemaName ?? node.DisplayText,
                };
                bool copied = _app.Clipboard?.TrySetClipboardData(qualified) ?? false;
                SetStatus(copied ? $"Copied '{qualified}' to clipboard." : $"Qualified name: {qualified}");
                break;

            case SchemaQuickAction.InsertIdentifier when ActiveTab is QueryTabView activeTab:
                string ident = node.Column?.Name ?? node.Table?.Name ?? node.SchemaName ?? string.Empty;
                activeTab.InsertTextAtCaret(ident);
                activeTab.Editor.SetFocus();
                SetStatus($"Inserted '{ident}'.");
                break;
        }
    }

    private void ToggleSchemaPane()
    {
        _schemaVisible = !_schemaVisible;
        _schemaPane.Visible = _schemaVisible;
        _rightContainer.X = _schemaVisible ? Pos.Right(_schemaPane) : 0;
        SaveWorkspaceState();
        SetNeedsLayout();
    }

    private void ToggleInspectorPane()
    {
        _inspectorVisible = !_inspectorVisible;
        _inspectorFrame.Visible = _inspectorVisible;
        _resultsTable.Width = _inspectorVisible ? Dim.Percent(58) : Dim.Fill();
        UpdateInspectorForSelection();
        SaveWorkspaceState();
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

        if (tab.IsRunning)
        {
            SetStatus("A query or export is already running in this tab. Press Ctrl+K to cancel.");
            return;
        }

        ExportRequest? request = ExportResultsDialog.Show(_app, tab.TableSource.Result);
        if (request is not null)
        {
            _ = ExportActiveTabAsync(tab, request);
        }
    }

    private async Task ExportActiveTabAsync(QueryTabView tab, ExportRequest request)
    {
        tab.IsRunning = true;
        using CancellationTokenSource exportCts = new();
        tab.ActiveExportCts = exportCts;

        string fileName = Path.GetFileName(request.FilePath);
        string formatLabel = request.Format.ToString().ToUpperInvariant();
        bool fetchingFull = request.ExportFullResultSet && tab.TableSource.Result.WasTruncated;

        SetStatus(fetchingFull
            ? $"Exporting full result set as {formatLabel} to {fileName}... (Ctrl+K to cancel)"
            : $"Exporting {tab.TableSource.Result.Rows.Count:N0} row(s) as {formatLabel} to {fileName}...");

        try
        {
            FullExportOutcome outcome = await FullResultExporter.ExportFromTabSessionAsync(
                session: tab.Session,
                currentResult: tab.TableSource.Result,
                lastExecutedSql: tab.LastExecutedSql,
                format: request.Format,
                filePath: request.FilePath,
                exportFullResultSet: request.ExportFullResultSet,
                commandTimeoutSeconds: 0,
                onProgress: rows => _app.Invoke(() =>
                    SetStatus($"Exporting as {formatLabel} to {fileName}... {rows:N0} row(s) written (Ctrl+K to cancel)")),
                cancellationToken: exportCts.Token).ConfigureAwait(false);

            _app.Invoke(() =>
            {
                tab.IsRunning = false;
                tab.ActiveExportCts = null;
                if (ReferenceEquals(ActiveTab, tab))
                {
                    SyncActiveTabToResults();
                }

                string scopeTag = outcome.ExportedFullResultSet ? "full result set" : "loaded rows";
                string warnSuffix = string.IsNullOrEmpty(outcome.Warning) ? string.Empty : $" — {outcome.Warning}";
                SetStatus($"Exported {outcome.RowsExported:N0} row(s) ({scopeTag}) as {formatLabel} to {outcome.FilePath} ({outcome.ElapsedMs} ms){warnSuffix}");
            });
        }
        catch (OperationCanceledException)
        {
            _app.Invoke(() =>
            {
                tab.IsRunning = false;
                tab.ActiveExportCts = null;
                if (ReferenceEquals(ActiveTab, tab))
                {
                    SyncActiveTabToResults();
                }

                SetStatus("Export canceled.");
            });
        }
        catch (Exception ex)
        {
            _app.Invoke(() =>
            {
                tab.IsRunning = false;
                tab.ActiveExportCts = null;
                if (ReferenceEquals(ActiveTab, tab))
                {
                    SyncActiveTabToResults();
                }

                SetStatus($"Export failed: {ex.Message}");
            });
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
            SaveWorkspaceState();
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

    private void OnEditorCaretOrTextActivity(QueryTabView tab, bool textChanged)
    {
        if (!ReferenceEquals(ActiveTab, tab))
        {
            return;
        }

        FunctionSignatureHelp? sig = _completionProvider.GetSignatureHelp(tab.Editor.Document, tab.Editor.CaretOffset);
        if (sig is not null)
        {
            SetStatus($"ƒ {sig.FormatActiveSignature()}");
        }

        if (textChanged && _lspClient is { IsRunning: true } lsp && _activeProfile?.Dialect == DatabaseDialect.Postgres)
        {
            string sql = tab.Editor.Text ?? string.Empty;
            string uri = tab.DocumentUri;
            _lspDebounceCts?.Cancel();
            _lspDebounceCts?.Dispose();
            CancellationTokenSource cts = new();
            _lspDebounceCts = cts;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(350, cts.Token).ConfigureAwait(false);
                    await lsp.DidOpenOrChangeAsync(uri, sql, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (IOException)
                {
                }
            });
        }
    }

    private async Task EnsureLanguageServerStartedAsync()
    {
        if (_lspClient is { IsRunning: true })
        {
            return;
        }

        PostgresLanguageServerClient? started = await PostgresLanguageServerClient
            .TryStartAsync(_settings.LanguageServerCommand)
            .ConfigureAwait(false);

        if (started is null)
        {
            return;
        }

        started.DiagnosticsReceived += (uri, diags) =>
        {
            _app.Invoke(() =>
            {
                if (ActiveTab?.DocumentUri != uri)
                {
                    return;
                }

                if (diags.Count > 0)
                {
                    SetStatus($"⚠ LSP ({diags.Count}): {diags[0].FormatSummary()}");
                }
            });
        };

        _lspClient = started;
    }

    private void ObserveJsonPathsFromResult(string profileName, QueryResult result)
    {
        if (result.Rows.Count == 0 || result.Columns.Count == 0)
        {
            return;
        }

        for (int c = 0; c < result.Columns.Count; c++)
        {
            ColumnMetadata col = result.Columns[c];
            if (!col.IsJson)
            {
                continue;
            }

            List<string?> samples = [];
            int limit = Math.Min(result.Rows.Count, 20);
            for (int r = 0; r < limit; r++)
            {
                if (c < result.Rows[r].Length && !string.IsNullOrWhiteSpace(result.Rows[r][c]))
                {
                    samples.Add(result.Rows[r][c]);
                }
            }

            IReadOnlyList<string> paths = JsonPathExtractor.ExtractPaths(samples);
            if (paths.Count == 0)
            {
                continue;
            }

            if (!_observedJsonPathsByProfile.TryGetValue(profileName, out Dictionary<string, IReadOnlyList<string>>? map))
            {
                map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
                _observedJsonPathsByProfile[profileName] = map;
            }

            if (map.TryGetValue(col.Name, out IReadOnlyList<string>? existing))
            {
                HashSet<string> merged = new(existing, StringComparer.Ordinal);
                foreach (string p in paths)
                {
                    merged.Add(p);
                }

                List<string> ordered = [.. merged];
                ordered.Sort(StringComparer.OrdinalIgnoreCase);
                map[col.Name] = ordered;
            }
            else
            {
                map[col.Name] = paths;
            }
        }
    }

    private void SetStatus(string text)
    {
        _statusInfoLabel.Text = text;
        _statusInfoLabel.SetNeedsDraw();
    }

    private void RequestQuit()
    {
        SaveWorkspaceState();
        _app.RequestStop(this);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SaveWorkspaceState();

            List<QueryTabView> tabsCopy = [.. _tabs];
            DatabaseProviderRegistry providers = _providers;
            PostgresLanguageServerClient? lsp = _lspClient;
            _lspDebounceCts?.Cancel();
            _lspDebounceCts?.Dispose();
            _ = Task.Run(async () =>
            {
                foreach (QueryTabView tab in tabsCopy)
                {
                    await tab.DisposeAsync().ConfigureAwait(false);
                }

                if (lsp is not null)
                {
                    await lsp.DisposeAsync().ConfigureAwait(false);
                }

                await providers.DisposeAsync().ConfigureAwait(false);
            });
        }

        base.Dispose(disposing);
    }
}
