using System.Text.Json;
using TerraScale.Engine.Query;

namespace TerraScale.Engine.Live;

public sealed record LiveQuerySpec(
    string Collection,
    QueryRequest? Query = null,
    AggregateRequest? Aggregate = null,
    SearchRequest? Search = null,
    string? DocumentId = null,
    IReadOnlyList<IncludeSpec>? Include = null,
    IReadOnlyList<string>? Select = null,
    bool IncludeTotal = false);

public sealed record LiveLimits(
    int MaxRowsPerQuery = 500,
    int MaxIncludeDepth = 2,
    int MaxIncludePerParent = 50,
    int MaxAggregateRows = 500,
    TimeSpan? QueryBudget = null,
    TimeSpan? TickSlice = null);

public sealed record LiveWatermark(
    long RestoreEpoch,
    string NodeId,
    long Seq,
    IReadOnlyDictionary<string, long> VersionVector);

public sealed record LiveRowSnapshot(
    string Id,
    string Hash,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyDictionary<string, JsonElement> Data)
{
    public int? DataBytes { get; init; }
}

public sealed record LiveQuerySnapshot(
    string Digest,
    IReadOnlyList<LiveRowSnapshot> Rows,
    long? Total,
    IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? AggregateRows = null);

public sealed record LiveQueryError(string Code, string Message, bool Retryable);

public readonly union LiveQueryItemOutcome(LiveQuerySnapshot, LiveQueryError);

public sealed record LiveBatchResult(
    LiveWatermark Watermark,
    IReadOnlyDictionary<string, LiveQueryItemOutcome> Results,
    IReadOnlyDictionary<string, TimeSpan> Costs,
    IReadOnlyDictionary<string, TimeSpan> Evaluations)
{
    public LiveSchemaState? Schema { get; init; }
}

public readonly union LiveBatchOutcome(LiveBatchResult, DatabaseAbsent, StorageFailure);

public sealed record LiveFieldSet(IReadOnlyList<string> Path, JsonElement Value);

public sealed record LiveFieldUnset(IReadOnlyList<string> Path);

public readonly union LiveFieldOp(LiveFieldSet, LiveFieldUnset);

public sealed record LiveRowChange(string Id, string Hash, IReadOnlyList<LiveFieldOp> Ops);

public sealed record LiveRowMove(string Id, string? AfterId);

public sealed record LiveQueryDelta(
    string Digest,
    bool Reset,
    IReadOnlyList<string> Removed,
    IReadOnlyList<LiveRowSnapshot> Put,
    IReadOnlyList<LiveRowChange> Changed,
    IReadOnlyList<LiveRowMove> Moved,
    long? Total,
    IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? AggregateRows = null);

public sealed record LiveDependencies(IReadOnlySet<string> Collections, IReadOnlySet<string> ReplicatedCollections);

public readonly union LiveDependenciesOutcome(LiveDependencies, DatabaseAbsent, StorageFailure);

public sealed record LiveResumeState(string? Digest, IReadOnlyDictionary<string, string>? Rows);

public static class LiveErrorCodes
{
    public const string InvalidSpec = "invalid_spec";
    public const string InvalidQuery = "invalid_query";
    public const string CollectionNotFound = "collection_not_found";
    public const string LimitExceeded = "limit_exceeded";
    public const string StorageFailure = "storage_failure";
    public const string ClockExpression = "live_clock_expression";
}
