using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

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
    public string EventId => FormatEventId(Seq, Hlc);

    [JsonIgnore]
    public SystemChangeScope? SystemScope { get; init; }

    public static string FormatEventId(long seq, long hlc) =>
        string.Create(CultureInfo.InvariantCulture, $"{seq}:{hlc}");

    public static string FormatEventId(string nodeId, long restoreEpoch, long seq, long hlc) =>
        string.Create(CultureInfo.InvariantCulture, $"{nodeId}:{restoreEpoch}:{seq}:{hlc}");
}

public sealed record RealtimeTerminationPayload(string Reason, string? LastEventId);

public readonly record struct RealtimeTermination(string EventType, string Reason);

public sealed record RealtimeSubscriberIdentity(string? ProjectId, string? Caller, bool Dashboard)
{
    public static RealtimeSubscriberIdentity DashboardFeed { get; } = new(null, null, Dashboard: true);

    public IReadOnlyList<string> WatchKeys { get; init; } = [];

    public bool UserSession { get; init; }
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

    public long? RestoreEpoch { get; init; }

    public long? Hlc { get; init; }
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
    public static RealtimeCursorOutcome Parse(string? lastEventId, string? afterSeq)
    {
        if (lastEventId is { Length: > 0 } header)
        {
            return ParseEventId(header.Trim());
        }

        if (afterSeq is { Length: > 0 } query)
        {
            return long.TryParse(query.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var seq)
                ? new RealtimeCursor(seq)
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
                && long.TryParse(parts[^2], NumberStyles.None, CultureInfo.InvariantCulture, out var v2Seq)
                && long.TryParse(parts[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var v2Hlc)
                    ? new RealtimeCursor(v2Seq) { NodeId = nodeId, RestoreEpoch = epoch, Hlc = v2Hlc }
                    : new RealtimeInvalidCursor("Last-Event-ID must be '{nodeId}:{restoreEpoch}:{seq}:{hlc}', '{seq}:{hlc}' or '{seq}'.");
        }

        var separator = value.IndexOf(':', StringComparison.Ordinal);
        var seqText = separator < 0 ? value : value[..separator];
        if (!long.TryParse(seqText, NumberStyles.None, CultureInfo.InvariantCulture, out var seq))
        {
            return new RealtimeInvalidCursor("Last-Event-ID must be '{seq}:{hlc}' or '{seq}'.");
        }

        long? hlc = null;
        if (separator >= 0)
        {
            if (!long.TryParse(value.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedHlc))
            {
                return new RealtimeInvalidCursor("Last-Event-ID must be '{seq}:{hlc}' or '{seq}'.");
            }

            hlc = parsedHlc;
        }

        return new RealtimeCursor(seq) { Hlc = hlc };
    }
}

public sealed class RealtimeSubscription : IDisposable
{
    private readonly Channel<RealtimeChangePayload> _channel;
    private readonly Action<RealtimeSubscription> _release;
    private readonly Lock _publishLock = new();
    private readonly Channel<bool> _reauthorize = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private int _overflowed;
    private bool _closed;
    private int _disposed;
    private RealtimeTermination? _termination;

    internal RealtimeSubscription(string topic, int capacity, RealtimeSubscriberIdentity identity, Action<RealtimeSubscription> release)
    {
        Topic = topic;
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

    public RealtimeSubscriberIdentity Identity { get; }

    internal RealtimeLease? Lease { get; set; }

    public ChannelReader<bool> ReauthorizeRequests => _reauthorize.Reader;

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

    public void RequestReauthorization() => _reauthorize.Writer.TryWrite(true);

    public ChannelReader<RealtimeChangePayload> Reader => _channel.Reader;

    public bool Overflowed => Volatile.Read(ref _overflowed) == 1;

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
        lock (_publishLock)
        {
            if (_closed || Volatile.Read(ref _overflowed) == 1)
            {
                return;
            }

            if (!_channel.Writer.TryWrite(payload))
            {
                Volatile.Write(ref _overflowed, 1);
                _closed = true;
                _channel.Writer.TryComplete();
            }
        }
    }

    public void Terminate(string eventType, string reason)
    {
        lock (_publishLock)
        {
            _termination ??= new RealtimeTermination(eventType, reason);
            _closed = true;
            _channel.Writer.TryComplete();
        }
    }

    internal void MarkOverflowed()
    {
        lock (_publishLock)
        {
            if (_closed)
            {
                return;
            }

            Volatile.Write(ref _overflowed, 1);
            _closed = true;
            _channel.Writer.TryComplete();
        }
    }

    internal void Close()
    {
        lock (_publishLock)
        {
            _closed = true;
            _channel.Writer.TryComplete();
        }
    }
}
