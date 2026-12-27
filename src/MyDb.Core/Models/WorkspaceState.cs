namespace MyDb.Core.Models;

public sealed record SavedQueryTab
{
    public required string Title { get; init; }
    public string Sql { get; set; } = string.Empty;
    public int CaretOffset { get; set; }
}

public sealed record WorkspaceState
{
    public string? LastProfileName { get; set; }
    public int ActiveTabIndex { get; set; }
    public bool SchemaVisible { get; set; } = true;
    public bool InspectorVisible { get; set; }
    public IReadOnlyList<SavedQueryTab> Tabs { get; set; } = [];
}
