using System.Text.Json;

namespace TerraScale;

public readonly record struct NoDocumentFound(string Collection);

public sealed record StoredDocument(
    string Id,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyDictionary<string, JsonElement> Data)
{
    public double? Score { get; init; }
}

public sealed record TypedDocument<T>(
    string Id,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    T Data,
    IReadOnlyDictionary<string, JsonElement> RawData)
{
    public double? Score { get; init; }
}

public sealed record UndecodableDocument(string Id, string Detail);

public sealed record TypedQueryPage<T>(
    IReadOnlyList<TypedDocument<T>> Items,
    long Total,
    int Limit,
    int Offset)
{
    public string? NextCursor { get; init; }

    public IReadOnlyList<UndecodableDocument> Undecodable { get; init; } = [];
}
