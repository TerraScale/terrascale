using System.Text.Json;

namespace TerraScale.Sdk;

public enum LiveStatus
{
    Connecting,
    Live,
    Reconnecting,
    Error,
    Closed,
}

public sealed record LiveSessionOptions
{
    public TimeSpan Debounce { get; init; } = TimeSpan.FromMilliseconds(16);

    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan MaxReconnectDelay { get; init; } = TimeSpan.FromSeconds(30);

    public int MaxReconnectAttempts { get; init; } = int.MaxValue;

    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan MutationTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public const int DefaultMaxEventBytes = SubscribeOptions.DefaultMaxEventBytes;

    public const int MinimumMaxEventBytes = SubscribeOptions.MinimumMaxEventBytes;

    public int MaxEventBytes { get; init; } = DefaultMaxEventBytes;
}

public sealed record LiveWatermark(long Epoch, string Node, long Seq, IReadOnlyDictionary<string, long> Vector)
{
    public long SeqOf(string node) =>
        Vector.TryGetValue(node, out var seq) ? seq : string.Equals(node, Node, StringComparison.Ordinal) ? Seq : 0;

    public bool Covers(CausalBookmark bookmark) => SeqOf(bookmark.OriginNode) >= bookmark.Seq;
}

public sealed record LiveError(string Code, string Message, bool Retryable);

public static class LiveErrorCodes
{
    public const string Revoked = "live_revoked";

    public const string Closed = "live_closed";

    public const string ProtocolError = "live_protocol_error";

    public const string ReconnectExhausted = "live_reconnect_exhausted";

    public const string QueryFailed = "live_query_failed";

    public const string SessionFailed = "live_session_failed";

    public const string InvalidDocument = ApiErrorCodes.InvalidDocument;

    public const string EventTooLarge = ApiErrorCodes.EventTooLarge;
}

public sealed record LiveFieldSet(IReadOnlyList<string> Path, JsonElement Value);

public sealed record LiveFieldRemoved(IReadOnlyList<string> Path);

public readonly union LiveFieldPatch(LiveFieldSet, LiveFieldRemoved);

public sealed record RowInserted<T>(string Id, string? AfterId, TypedDocument<T> Row);

public sealed record RowUpdated<T>(string Id, TypedDocument<T> Row, IReadOnlyList<LiveFieldPatch> Patches);

public sealed record RowInserted(string Id, string? AfterId, StoredDocument Row);

public sealed record RowUpdated(string Id, StoredDocument Row, IReadOnlyList<LiveFieldPatch> Patches);

public sealed record RowRemoved(string Id);

public sealed record RowMoved(string Id, string? AfterId);

public readonly union LiveOp<T>(RowInserted<T>, RowUpdated<T>, RowRemoved, RowMoved);

public readonly union LiveOp(RowInserted, RowUpdated, RowRemoved, RowMoved);

public sealed record LiveResult<T>(
    IReadOnlyList<TypedDocument<T>> Items,
    IReadOnlyDictionary<string, TypedDocument<T>> ById,
    long? Total,
    LiveStatus Status,
    LiveWatermark? Watermark,
    LiveError? Error);

public sealed record LiveResult(
    IReadOnlyList<StoredDocument> Items,
    IReadOnlyDictionary<string, StoredDocument> ById,
    long? Total,
    LiveStatus Status,
    LiveWatermark? Watermark,
    LiveError? Error);

public sealed record LiveAggregateResult(
    IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> Rows,
    LiveStatus Status,
    LiveWatermark? Watermark,
    LiveError? Error);

public sealed record LiveReset<T>(LiveResult<T> Result);

public sealed record LiveDelta<T>(IReadOnlyList<LiveOp<T>> Ops, long? Total, LiveWatermark? Watermark);

public sealed record LiveReset(LiveResult Result);

public sealed record LiveDelta(IReadOnlyList<LiveOp> Ops, long? Total, LiveWatermark? Watermark);

public sealed record LiveFailed(LiveError Error);

public readonly union LiveChange<T>(LiveReset<T>, LiveDelta<T>, LiveFailed);

public readonly union LiveChange(LiveReset, LiveDelta, LiveFailed);

public sealed record MutationSettled(string Id, CausalBookmark? Bookmark);

public sealed record MutationRejected(string Id, ApiFailure Failure);

public sealed record MutationTimedOut(string Id, CausalBookmark? Bookmark);

public sealed record MutationOutcomeUnknown(string Id, ApiFailure Failure);

public readonly union LiveMutationOutcome(MutationSettled, MutationRejected, MutationTimedOut, MutationOutcomeUnknown);
