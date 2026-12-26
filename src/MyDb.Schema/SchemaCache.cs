using System.Collections.Concurrent;

namespace MyDb.Schema;

/// <summary>
/// Lock-free atomic cache of SchemaSnapshot instances keyed by profile name.
/// </summary>
public sealed class SchemaCache
{
    private readonly ConcurrentDictionary<string, SchemaSnapshot> _snapshots = new(StringComparer.OrdinalIgnoreCase);

    public SchemaSnapshot GetOrEmpty(string profileName)
        => _snapshots.TryGetValue(profileName, out SchemaSnapshot? snapshot) ? snapshot : SchemaSnapshot.Empty;

    public bool TryGet(string profileName, out SchemaSnapshot snapshot)
    {
        if (_snapshots.TryGetValue(profileName, out SchemaSnapshot? found))
        {
            snapshot = found;
            return true;
        }

        snapshot = SchemaSnapshot.Empty;
        return false;
    }

    public void Publish(string profileName, SchemaSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _snapshots[profileName] = snapshot;
    }

    public void Invalidate(string profileName) => _snapshots.TryRemove(profileName, out _);
}
