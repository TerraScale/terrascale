using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale.Sdk;

[JsonConverter(typeof(JsonStringEnumConverter<FilterOperator>))]
public enum FilterOperator
{
    Eq,
    Neq,
    Gt,
    Gte,
    Lt,
    Lte,
    In,
    Contains,
    StartsWith,
    EndsWith,
    IsNull,
    And,
    Or,
    Not,
    Relation,
    NotIn,
    IContains,
    ArrayContains,
    Exists,
}

[JsonConverter(typeof(JsonStringEnumConverter<SortDirection>))]
public enum SortDirection
{
    Asc,
    Desc,
}

[JsonConverter(typeof(JsonStringEnumConverter<AggregateFunction>))]
public enum AggregateFunction
{
    Count,
    Sum,
    Avg,
    Min,
    Max,
}

[JsonConverter(typeof(JsonStringEnumConverter<TransactionOpKind>))]
public enum TransactionOpKind
{
    Create,
    Update,
    Upsert,
    Delete,
    Enqueue,
}

public sealed record FilterNode(
    FilterOperator Op,
    string? Field = null,
    FilterValue? Value = null,
    IReadOnlyList<FilterNode>? Children = null,
    string? RelationName = null,
    FilterNode? RelationFilter = null);

public sealed record SortSpec(
    string Field,
    SortDirection Direction = SortDirection.Asc);

public sealed record IncludeSpec(
    string Relation,
    string? As = null,
    FilterNode? Where = null,
    IReadOnlyList<SortSpec>? Sort = null,
    int? Limit = null,
    IReadOnlyList<IncludeSpec>? Include = null);

public sealed record QueryRequest(
    FilterNode? Where = null,
    IReadOnlyList<SortSpec>? Sort = null,
    IReadOnlyList<IncludeSpec>? Include = null,
    IReadOnlyList<string>? Select = null,
    int Limit = 50,
    int Offset = 0)
{
    public string? Cursor { get; init; }

    public bool? IncludeTotal { get; init; }
}

public sealed record AggregateMetric(
    string As,
    AggregateFunction Function,
    string? Field = null);

public sealed record AggregateRequest(
    FilterNode? Where = null,
    IReadOnlyList<string>? GroupBy = null,
    IReadOnlyList<AggregateMetric>? Metrics = null);

public sealed record SearchRequest(
    string Query,
    int Limit = 20,
    int Offset = 0,
    FilterNode? Where = null,
    IReadOnlyList<IncludeSpec>? Include = null,
    IReadOnlyList<string>? Select = null,
    bool IncludeTotal = true);

public sealed record VectorSearchRequest(
    string Field,
    IReadOnlyList<float> Vector,
    FilterNode? Where = null,
    int Limit = VectorSearchRequest.DefaultLimit)
{
    public const int DefaultLimit = 10;

    public const int MaxLimit = 100;
}

public sealed record VectorSearchHit(string Id, double Score);

public sealed record VectorSearchResponse(IReadOnlyList<VectorSearchHit> Items);

public sealed record ListDocumentsOptions
{
    public int? Limit { get; init; }

    public int? Offset { get; init; }

    public string? Cursor { get; init; }

    public bool? IncludeTotal { get; init; }

    public IReadOnlyList<SortSpec>? Sort { get; init; }

    public IReadOnlyList<string>? Include { get; init; }

    public IReadOnlyList<string>? Select { get; init; }

    public FilterNode? Where { get; init; }
}

public sealed record GetDocumentOptions(IEnumerable<string>? Include = null, IEnumerable<string>? Select = null);

public readonly record struct NoDocumentFound(string Collection);

public sealed record TransactionOperation(
    TransactionOpKind Op,
    string Collection,
    string? Id = null,
    JsonElement? Data = null);

public sealed record TransactionRequest(IReadOnlyList<TransactionOperation> Operations);

public sealed record StoredDocument(
    string Id,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyDictionary<string, JsonElement> Data);

public sealed record QueryResponse(
    IReadOnlyList<StoredDocument> Items,
    long Total,
    int Limit,
    int Offset)
{
    public string? NextCursor { get; init; }
}

public sealed record AggregateResponse(IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> Rows);

internal sealed record CountDocumentsResponse(long Count);

public sealed record TransactionResultItem(
    TransactionOpKind Op,
    string Collection,
    string Id,
    StoredDocument? Document);

public sealed record TransactionResponse(IReadOnlyList<TransactionResultItem> Results);

public sealed record TypedDocument<T>(
    string Id,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    T Data,
    IReadOnlyDictionary<string, JsonElement> RawData);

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
