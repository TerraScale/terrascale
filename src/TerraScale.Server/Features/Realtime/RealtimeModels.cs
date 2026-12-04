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
}

public sealed record RealtimeOverflowPayload(string Reason, string? LastEventId);

public readonly record struct RealtimeCapacityExceeded(int MaxSubscribers, TimeSpan RetryAfter);

public readonly union SubscribeOutcome(RealtimeSubscription, RealtimeCapacityExceeded);

public readonly record struct RealtimeCursor(long AfterSeq);

public readonly record struct RealtimeNoCursor;

public readonly record struct RealtimeInvalidCursor(string Message);

public readonly union RealtimeCursorOutcome(RealtimeCursor, RealtimeNoCursor, RealtimeInvalidCursor);

public static class RealtimeEventTypes
{
    public const string Insert = "insert";

    public const string Update = "update";

    public const string Delete = "delete";

    public const string Overflow = "overflow";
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
        var separator = value.IndexOf(':', StringComparison.Ordinal);
        var seqText = separator < 0 ? value : value[..separator];
        if (!long.TryParse(seqText, NumberStyles.None, CultureInfo.InvariantCulture, out var seq))
        {
            return new RealtimeInvalidCursor("Last-Event-ID must be '{seq}:{hlc}' or '{seq}'.");
        }

        if (separator >= 0 && !long.TryParse(value.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            return new RealtimeInvalidCursor("Last-Event-ID must be '{seq}:{hlc}' or '{seq}'.");
        }

        return new RealtimeCursor(seq);
    }
}

public sealed class RealtimeSubscription : IDisposable
{
    private readonly Channel<RealtimeChangePayload> _channel;
    private readonly Action<RealtimeSubscription> _release;
    private readonly Lock _publishLock = new();
    private int _overflowed;
    private bool _closed;
    private int _disposed;

    internal RealtimeSubscription(string topic, int capacity, Action<RealtimeSubscription> release)
    {
        Topic = topic;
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

    internal void Close()
    {
        lock (_publishLock)
        {
            _closed = true;
            _channel.Writer.TryComplete();
        }
    }
}
