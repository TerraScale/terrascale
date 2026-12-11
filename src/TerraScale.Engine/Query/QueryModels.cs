using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale.Engine.Query;

[JsonConverter(typeof(StrictEnumConverter<FilterOperator>))]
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

[JsonConverter(typeof(StrictEnumConverter<SortDirection>))]
public enum SortDirection
{
    Asc,
    Desc,
}

[JsonConverter(typeof(StrictEnumConverter<AggregateFunction>))]
public enum AggregateFunction
{
    Count,
    Sum,
    Avg,
    Min,
    Max,
}

[JsonConverter(typeof(FilterNodeJsonConverter))]
public sealed record FilterNode(
    FilterOperator Op,
    string? Field = null,
    JsonElement? Value = null,
    IReadOnlyList<FilterNode>? Children = null,
    string? RelationName = null,
    FilterNode? RelationFilter = null);

[JsonConverter(typeof(SortSpecJsonConverter))]
public sealed record SortSpec(
    string Field,
    SortDirection Direction = SortDirection.Asc);

[JsonConverter(typeof(IncludeSpecJsonConverter))]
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
    int Offset = 0,
    string? Cursor = null,
    bool IncludeTotal = true);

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

[JsonConverter(typeof(StrictEnumConverter<TransactionOpKind>))]
public enum TransactionOpKind
{
    Create,
    Update,
    Upsert,
    Delete,
}

public sealed record TransactionOperation(
    TransactionOpKind Op,
    string Collection,
    string? Id = null,
    JsonElement? Data = null);

public sealed record TransactionRequest(
    IReadOnlyList<TransactionOperation> Operations);

public sealed record StoredDocument(
    string Id,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    [property: JsonConverter(typeof(DocumentDataJsonConverter))] IReadOnlyDictionary<string, JsonElement> Data)
{
    internal string? PreSerializedSnapshot { get; init; }

    internal int PreSerializedDataStart { get; init; }

    internal IReadOnlyDictionary<string, JsonElement>? PreSerializedForData { get; init; }

    public bool TryGetPreSerializedDataJson(out ReadOnlySpan<char> json)
    {
        if (PreSerializedSnapshot is { } raw
            && ReferenceEquals(PreSerializedForData, Data)
            && PreSerializedDataStart > 0
            && PreSerializedDataStart < raw.Length - 1)
        {
            json = raw.AsSpan(PreSerializedDataStart, raw.Length - PreSerializedDataStart - 1);
            return true;
        }

        json = default;
        return false;
    }

    public bool Equals(StoredDocument? other) =>
        other is not null
        && string.Equals(Id, other.Id, StringComparison.Ordinal)
        && CreatedAt.Equals(other.CreatedAt)
        && UpdatedAt.Equals(other.UpdatedAt)
        && EqualityComparer<IReadOnlyDictionary<string, JsonElement>>.Default.Equals(Data, other.Data);

    public override int GetHashCode() => HashCode.Combine(Id, CreatedAt, UpdatedAt, Data);
}

public sealed record QueryResponse(
    IReadOnlyList<StoredDocument> Items,
    long Total,
    int Limit,
    int Offset,
    string? NextCursor = null);

public sealed record AggregateResponse(
    IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> Rows);

public sealed record TransactionResultItem(
    TransactionOpKind Op,
    string Collection,
    string Id,
    StoredDocument? Document);

public sealed record TransactionResponse(
    IReadOnlyList<TransactionResultItem> Results);
