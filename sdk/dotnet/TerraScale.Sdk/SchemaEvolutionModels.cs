using System.Text.Json;

namespace TerraScale.Sdk;

public sealed record IndexInfo(string Name, IReadOnlyList<string> Fields, bool Unique, bool Implicit);

public sealed record BulkUpdateRequest(FilterNode Where, JsonElement Set);

public sealed record BulkDeleteRequest(FilterNode Where);

public sealed record BulkWriteResponse(int Matched, int Affected, IReadOnlyList<string> Ids);

public sealed record HydrateDatabaseResponse(string DatabaseKey, string DatabaseName, string Tier, bool Hydrated, long RawBytes);

public sealed record UpdateOptions
{
    public DateTimeOffset? ExpectedUpdatedAt { get; init; }

    public IReadOnlyList<string>? Unset { get; init; }
}

public static class DocumentPatch
{
    public const string UnsetKey = "$unset";

    public const string ExpectedUpdatedAtQuery = "expectedUpdatedAt";
}
