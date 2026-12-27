using System.Text.Json;
using MyDb.Core.Models;
using MyDb.Core.Serialization;

namespace MyDb.Core.Config;

/// <summary>
/// Persists open TUI tabs, unsaved SQL buffers, pane visibility, and last active profile to workspace.json.
/// </summary>
public sealed class WorkspaceStore
{
    private readonly string _workspacePath;

    public WorkspaceStore(string? configDirectory = null)
    {
        _workspacePath = ConfigPaths.GetWorkspacePath(configDirectory);
    }

    public string WorkspacePath => _workspacePath;

    public WorkspaceState Load()
    {
        if (!File.Exists(_workspacePath))
        {
            return new WorkspaceState();
        }

        try
        {
            string json = File.ReadAllText(_workspacePath);
            WorkspaceState? state = JsonSerializer.Deserialize(json, MyDbJsonContext.Default.WorkspaceState);
            if (state is null)
            {
                return new WorkspaceState();
            }

            int clampedIndex = state.Tabs.Count > 0
                ? Math.Clamp(state.ActiveTabIndex, 0, state.Tabs.Count - 1)
                : 0;

            return state with { ActiveTabIndex = clampedIndex };
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new WorkspaceState();
        }
    }

    public void Save(WorkspaceState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        string? dir = Path.GetDirectoryName(_workspacePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(state, MyDbJsonContext.Default.WorkspaceState);
        File.WriteAllText(_workspacePath, json + Environment.NewLine);
    }
}
