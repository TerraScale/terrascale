using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale;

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
    Between,
    IsEmpty,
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
    Ack,
    Check,
    Publish,
}

public sealed record FilterNode(
    FilterOperator Op,
    string? Field = null,
    FilterValue? Value = null,
    IReadOnlyList<FilterNode>? Children = null,
    string? RelationName = null,
    FilterNode? RelationFilter = null)
{
    public IReadOnlyList<string>? Fields { get; init; }

    public IReadOnlyList<ExprNode>? Args { get; init; }
}

public sealed record SortSpec(
    string Field,
    SortDirection Direction = SortDirection.Asc)
{
    public ExprNode? Expr { get; init; }

    public static SortSpec ByExpr(ExprNode expression, SortDirection direction = SortDirection.Asc)
    {
        ArgumentNullException.ThrowIfNull(expression);
        return new SortSpec(null!, direction) { Expr = expression };
    }
}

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

    [JsonIgnore]
    public IReadOnlyList<ComputedField>? Computed { get; init; }
}

public sealed record AggregateMetric(
    string As,
    AggregateFunction Function,
    string? Field = null)
{
    public ExprNode? Expr { get; init; }
}

public sealed record AggregateRequest(
    FilterNode? Where = null,
    IReadOnlyList<string>? GroupBy = null,
    IReadOnlyList<AggregateMetric>? Metrics = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Explain { get; init; }

    public AggregateNumbers? Numbers { get; init; }

    [JsonIgnore]
    public IReadOnlyList<AggregateGroup>? Groups { get; init; }

    public FilterNode? Having { get; init; }

    public IReadOnlyList<SortSpec>? Sort { get; init; }

    public int? Limit { get; init; }

    public string? Cursor { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<AggregateNumbers>))]
public enum AggregateNumbers
{
    Json,
    Text,
}

public sealed record QueryPlan(
    string Access,
    string? Index,
    bool Covering,
    bool Sorted,
    string? Warning,
    string Summary);

public sealed record SearchRequest(
    string Query,
    int Limit = 20,
    int Offset = 0,
    FilterNode? Where = null,
    IReadOnlyList<IncludeSpec>? Include = null,
    IReadOnlyList<string>? Select = null,
    bool IncludeTotal = true)
{
    public SearchMatch? Match { get; init; }

    public IReadOnlyList<SearchLanguage>? Languages { get; init; }

    public bool? Scores { get; init; }

    public bool? IdsOnly { get; init; }

    public SearchVector? Vector { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<SearchMatch>))]
public enum SearchMatch
{
    All,
    Any,
}

[JsonConverter(typeof(JsonStringEnumConverter<SearchLanguage>))]
public enum SearchLanguage
{
    Pt,
    En,
}

public sealed record SearchVector(string Field, IReadOnlyList<float> Vector);

public sealed record SearchHit(string Id, double Score);

public sealed record SearchHits(IReadOnlyList<SearchHit> Items, long Total, int Limit, int Offset);

public sealed record VectorSearchRequest(
    string Field,
    IReadOnlyList<float> Vector,
    FilterNode? Where = null,
    int Limit = VectorSearchRequest.DefaultLimit)
{
    public const int DefaultLimit = 10;

    public const int MaxLimit = 1000;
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

public sealed record TransactionOperation(
    TransactionOpKind Op,
    string Collection,
    string? Id = null,
    JsonElement? Data = null)
{
    public DateTimeOffset? IfUpdatedAt { get; init; }

    public bool? IfExists { get; init; }
}

public sealed record TransactionRequest(IReadOnlyList<TransactionOperation> Operations)
{
    public bool? ReturnDocuments { get; init; }
}

public sealed record QueryResponse(
    IReadOnlyList<StoredDocument> Items,
    long Total,
    int Limit,
    int Offset)
{
    public string? NextCursor { get; init; }
}

public sealed record AggregateResponse(IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> Rows)
{
    public AggregateNumbers? Numbers { get; init; }

    public QueryPlan? Plan { get; init; }

    public string? NextCursor { get; init; }
}

internal sealed record CountDocumentsResponse(long Count);

public sealed record TransactionResultItem(
    TransactionOpKind Op,
    string Collection,
    string Id,
    StoredDocument? Document)
{
    public DateTimeOffset? UpdatedAt { get; init; }

    public bool Missing { get; init; }
}

public sealed record TransactionResponse(IReadOnlyList<TransactionResultItem> Results);
