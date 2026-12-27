using System.Text.Json;
using System.Text.Json.Serialization;
using MyDb.Core.Models;

namespace MyDb.Core.Serialization;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(ProfilesConfig))]
[JsonSerializable(typeof(ConnectionProfile))]
[JsonSerializable(typeof(IReadOnlyList<ConnectionProfile>))]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(WorkspaceState))]
[JsonSerializable(typeof(SavedQueryTab))]
[JsonSerializable(typeof(QueryHistoryEntry))]
[JsonSerializable(typeof(IReadOnlyList<QueryHistoryEntry>))]
public partial class MyDbJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(QueryHistoryEntry))]
public partial class MyDbCompactJsonContext : JsonSerializerContext;
