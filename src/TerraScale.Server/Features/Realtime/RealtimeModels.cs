using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Realtime;

public sealed record RealtimeChangePayload(
    long Seq,
    long Hlc,
    string OpId,
    string OriginNode,
    string EventType,
    string Database,
    string Collection,
    string DocumentId,
    JsonElement? Document,
    DateTimeOffset Timestamp)
{
    [JsonIgnore]
    public SystemChangeScope? SystemScope { get; init; }

    public string? DocumentOmitted { get; init; }

    [JsonIgnore]
    public ReadOnlyMemory<byte> SerializedUtf8 { get; init; }

    public static string FormatEventId(string nodeId, long restoreEpoch, long seq, long hlc) =>
        string.Create(CultureInfo.InvariantCulture, $"{nodeId}:{restoreEpoch}:{seq}:{hlc}");
}

public sealed record RealtimeTerminationPayload(string Reason, string? LastEventId);

public readonly record struct RealtimeTermination(string EventType, string Reason);

public sealed record RealtimeSubscriberIdentity(string? ProjectId, string? Caller, bool Dashboard)
{
    public static RealtimeSubscriberIdentity DashboardFeed { get; } = new(null, null, Dashboard: true);

    public IReadOnlyList<string> WatchKeys { get; init; } = [];

    public string? UserId { get; init; }

    public bool UserSession => UserId is not null;
}

public sealed record RealtimeStreamFilter(IReadOnlySet<string>? EventTypes, string? DocumentId)
{
    public static RealtimeStreamFilter All { get; } = new(null, null);

    public bool Matches(RealtimeChangePayload payload) =>
        (EventTypes is null || EventTypes.Contains(payload.EventType))
        && (DocumentId is null || string.Equals(DocumentId, payload.DocumentId, StringComparison.Ordinal));
}

public sealed record RealtimeOverflowPayload(string Reason, string? LastEventId);

public readonly record struct RealtimeCapacityExceeded(int MaxSubscribers, TimeSpan RetryAfter)
{
    public string Scope { get; init; } = "node";
}

public readonly union SubscribeOutcome(RealtimeSubscription, RealtimeCapacityExceeded);

public readonly union AcquireLeaseOutcome(RealtimeLease, RealtimeCapacityExceeded);

public readonly record struct RealtimeCursor(long AfterSeq)
{
    public string? NodeId { get; init; }

    public long RestoreEpoch { get; init; }

    public bool Explicit { get; init; }
}

public readonly record struct RealtimeNoCursor;

public readonly record struct RealtimeInvalidCursor(string Message);

public readonly union RealtimeCursorOutcome(RealtimeCursor, RealtimeNoCursor, RealtimeInvalidCursor);

public static class RealtimeEventTypes
{
    public const string Insert = "insert";

    public const string Update = "update";

    public const string Delete = "delete";

    public const string Overflow = "overflow";

    public const string Shutdown = "shutdown";

    public const string Revoked = "revoked";

    public const string Closed = "closed";

    public static IReadOnlyList<string> Document { get; } = [Insert, Update, Delete];
}

public static class RealtimeCursorParser
{
    private const string InvalidEventId = "Last-Event-ID must be an event id this API sent: '{nodeId}:{restoreEpoch}:{seq}:{hlc}'.";

    public static RealtimeCursorOutcome Parse(string? lastEventId, string? afterSeq)
    {
        if (lastEventId is { Length: > 0 } header)
        {
            return ParseEventId(header.Trim());
        }

        if (afterSeq is { Length: > 0 } query)
        {
            return long.TryParse(query.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var seq)
                ? new RealtimeCursor(seq) { Explicit = true }
                : new RealtimeInvalidCursor("afterSeq must be a non-negative integer.");
        }

        return new RealtimeNoCursor();
    }

    private static RealtimeCursorOutcome ParseEventId(string value)
    {
        var parts = value.Split(':');
        if (parts.Length >= 4)
        {
            var nodeId = string.Join(':', parts[..^3]);
            return nodeId.Length > 0
                && long.TryParse(parts[^3], NumberStyles.None, CultureInfo.InvariantCulture, out var epoch)
                && long.TryParse(parts[^2], NumberStyles.None, CultureInfo.InvariantCulture, out var scopedSeq)
                && long.TryParse(parts[^1], NumberStyles.None, CultureInfo.InvariantCulture, out _)
                    ? new RealtimeCursor(scopedSeq) { NodeId = nodeId, RestoreEpoch = epoch }
                    : new RealtimeInvalidCursor(InvalidEventId);
        }

        var separator = value.IndexOf(':', StringComparison.Ordinal);
        var seqText = separator < 0 ? value : value[..separator];
        return long.TryParse(seqText, NumberStyles.None, CultureInfo.InvariantCulture, out var seq)
            && (separator < 0 || long.TryParse(value.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out _))
                ? new RealtimeCursor(seq)
                : new RealtimeInvalidCursor(InvalidEventId);
    }
}

internal enum RealtimeTopicScope : byte
{
    Collection = 1,
    Database = 2,
    Project = 3,
    System = 4,
}

internal readonly struct RealtimeTopicKey(RealtimeTopicScope scope, string primary, string secondary) : IEquatable<RealtimeTopicKey>
{
    public RealtimeTopicScope Scope { get; } = scope;

    public string Primary { get; } = primary;

    public string Secondary { get; } = secondary;

    public bool Equals(RealtimeTopicKey other) =>
        Scope == other.Scope
        && string.Equals(Primary, other.Primary, StringComparison.Ordinal)
        && string.Equals(Secondary, other.Secondary, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is RealtimeTopicKey other && Equals(other);

    public override int GetHashCode() =>
        HashCode.Combine((int)Scope, StringComparer.Ordinal.GetHashCode(Primary), StringComparer.Ordinal.GetHashCode(Secondary));
}

public sealed class RealtimeSubscription : IDisposable
{
    private readonly Channel<RealtimeChangePayload> _channel;
    private readonly Action<RealtimeSubscription> _release;
    private readonly Lock _publishLock = new();
    private readonly CoalescingSignal _reauthorize = new(singleReader: false);
    private int _overflowed;
    private int _closed;
    private int _disposed;
    private RealtimeTermination? _termination;

    internal RealtimeSubscription(string topic, RealtimeTopicKey topicKey, int capacity, RealtimeSubscriberIdentity identity, Action<RealtimeSubscription> release)
    {
        Topic = topic;
        TopicKey = topicKey;
        Identity = identity;
        _release = release;
        _channel = Channel.CreateBounded<RealtimeChangePayload>(
            new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });
    }

    public string Topic { get; }

    internal RealtimeTopicKey TopicKey { get; }

    public RealtimeSubscriberIdentity Identity { get; }

    internal RealtimeLease? Lease { get; set; }

    internal ValueTask<bool> WaitForReauthorizationRequestAsync(CancellationToken cancellationToken) =>
        _reauthorize.WaitForSignalAsync(cancellationToken);

    internal void DrainReauthorizationRequests() => _reauthorize.Drain();

    public RealtimeTermination? Termination
    {
        get
        {
            lock (_publishLock)
            {
                return _termination;
            }
        }
    }

    public void RequestReauthorization() => _reauthorize.Set();

    internal IAsyncEnumerable<RealtimeChangePayload> ReadChangesAsync(CancellationToken cancellationToken) =>
        _channel.Reader.ReadAllAsync(cancellationToken);

    internal ValueTask<bool> WaitForChangesAsync(CancellationToken cancellationToken) =>
        _channel.Reader.WaitToReadAsync(cancellationToken);

    internal bool TryReadChange([System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out RealtimeChangePayload payload) =>
        _channel.Reader.TryRead(out payload);

    public bool Overflowed => Volatile.Read(ref _overflowed) == 1;

    internal bool IsClosed => Volatile.Read(ref _closed) != 0;

    public bool IsDisposed => Volatile.Read(ref _disposed) == 1;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Close();
            _release(this);
        }
    }

    internal void Publish(RealtimeChangePayload payload)
    {
        if (IsClosed || Overflowed)
        {
            return;
        }

        if (_channel.Writer.TryWrite(payload))
        {
            return;
        }

        var complete = false;
        lock (_publishLock)
        {
            if (_closed == 0 && _overflowed == 0)
            {
                Volatile.Write(ref _overflowed, 1);
                Volatile.Write(ref _closed, 1);
                complete = true;
            }
        }

        if (complete)
        {
            _channel.Writer.TryComplete();
        }
    }

    public void Terminate(string eventType, string reason)
    {
        lock (_publishLock)
        {
            _termination ??= new RealtimeTermination(eventType, reason);
            Volatile.Write(ref _closed, 1);
        }

        _channel.Writer.TryComplete();
    }

    internal void MarkOverflowed()
    {
        var complete = false;
        lock (_publishLock)
        {
            if (_closed == 0)
            {
                Volatile.Write(ref _overflowed, 1);
                Volatile.Write(ref _closed, 1);
                complete = true;
            }
        }

        if (complete)
        {
            _channel.Writer.TryComplete();
        }
    }

    internal void Close()
    {
        lock (_publishLock)
        {
            Volatile.Write(ref _closed, 1);
        }

        _channel.Writer.TryComplete();
    }
}
