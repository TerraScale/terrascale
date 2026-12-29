using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale;

internal sealed record ChangeStreamScope(string EventsPath, string ProjectId, string? Database, string? Collection, bool Resumable);

public sealed class ChangeSubscription : IAsyncDisposable
{
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    private readonly SdkTransport _transport;
    private readonly ChangeStreamScope _scope;
    private readonly SubscribeOptions _options;
    private readonly CancellationTokenSource _disposed = new();
    private readonly CancellationToken _disposedToken;
    private readonly Lock _gate = new();
    private SseConnection? _connection;
    private string? _lastEventId;
    private SubscriptionEnd? _end;
    private ApiFailure? _error;
    private bool _hasError;
    private bool _fromNow;
    private string? _deserializationError;
    private int _reading;
    private int _disposeState;

    internal ChangeSubscription(SdkTransport transport, ChangeStreamScope scope, SubscribeOptions options, SseConnection connection)
    {
        _transport = transport;
        _scope = scope;
        _options = options;
        _connection = connection;
        _lastEventId = options.LastEventId;
        _disposedToken = _disposed.Token;
    }

    public string ProjectId => _scope.ProjectId;

    public string? Database => _scope.Database;

    public string? Collection => _scope.Collection;

    public bool Resumable => _scope.Resumable;

    public string? LastEventId => Volatile.Read(ref _lastEventId);

    public SubscriptionEnd? End
    {
        get
        {
            lock (_gate)
            {
                return _end;
            }
        }
    }

    public ApiFailure? Error
    {
        get
        {
            if (!Volatile.Read(ref _hasError))
            {
                return null;
            }
            lock (_gate)
            {
                return _error;
            }
        }
    }

    public string? DeserializationError
    {
        get
        {
            lock (_gate)
            {
                return _deserializationError;
            }
        }
    }

    public IAsyncEnumerable<ChangeStreamEvent> ReadAllAsync(CancellationToken cancellationToken = default) =>
        ReadAllCoreAsync<object, CollectionChangeEvent, ChangeStreamEvent>(
            null,
            null,
            null,
            static (parser, received, fallbackId, _, _, _, out parsed, out parseError) =>
            {
                var step = ToStep(parser.Parse(received, fallbackId));
                parsed = step.Change;
                parseError = step.Error;
                return parsed is not null;
            },
            static change => change,
            static resync => resync,
            static change => change.IsOverflow,
            static change => change.OverflowReason,
            static change => change.EventId,
            cancellationToken);

    internal IAsyncEnumerable<ChangeStreamEvent<T>> ReadAllTypedAsync<T>(
        JsonTypeInfo<T> typeInfo,
        ITerraScaleDocumentCodec<T>? codec,
        Action<string?> onDeserializationError,
        CancellationToken cancellationToken) =>
        ReadAllCoreAsync<T, CollectionChangeEvent<T>, ChangeStreamEvent<T>>(
            typeInfo,
            codec,
            onDeserializationError,
            static (parser, received, fallbackId, info, docCodec, onError, out typed, out parseError) =>
            {
                if (!parser.TryParseTyped(received, fallbackId, info!, docCodec, out typed, out var deserError, out parseError))
                {
                    return false;
                }
                if (deserError is not null)
                {
                    onError?.Invoke(deserError);
                }
                return true;
            },
            static change => change,
            static resync => resync,
            static change => change.IsOverflow,
            static change => change.OverflowReason,
            static change => change.Raw.EventId,
            cancellationToken);

    private delegate bool EventParserFunc<TInfo, TItem>(
        ChangeEventParser parser,
        ServerSentEvent received,
        string? fallbackId,
        JsonTypeInfo<TInfo>? typeInfo,
        ITerraScaleDocumentCodec<TInfo>? codec,
        Action<string?>? onDeserializationError,
        out TItem? parsed,
        out string? parseError)
        where TItem : class;

    private async IAsyncEnumerable<TOut> ReadAllCoreAsync<TInfo, TItem, TOut>(
        JsonTypeInfo<TInfo>? typeInfo,
        ITerraScaleDocumentCodec<TInfo>? codec,
        Action<string?>? onDeserializationError,
        EventParserFunc<TInfo, TItem> parse,
        Func<TItem, TOut> wrapItem,
        Func<ChangeResync, TOut> wrapResync,
        Func<TItem, bool> isOverflow,
        Func<TItem, string?> overflowReason,
        Func<TItem, string> eventIdOf,
        [EnumeratorCancellation] CancellationToken cancellationToken)
        where TItem : class
    {
        if (Interlocked.Exchange(ref _reading, 1) != 0)
        {
            throw new InvalidOperationException("A change subscription can only be enumerated once.");
        }
        if (Volatile.Read(ref _disposeState) != 0)
        {
            yield break;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposedToken);
        var token = linked.Token;
        var attempts = 0;
        var retryDelay = _options.ReconnectDelay;
        var parser = new ChangeEventParser();
        var resyncs = _options.ResyncOnOverflow && _options.Reconnect;
        var oversized = false;
        var idleEnabled = IdleWatchdog.IsEnabled(_options.IdleTimeout);
        ApiFailure? lastFailure = null;
        ChangeResync? resync = null;
        var currentEventId = Volatile.Read(ref _lastEventId);
        while (CurrentConnection() is { } connection)
        {
            var stop = StreamStop.Reconnect;
            var applied = false;
            var endedTooLarge = false;
            var idle = idleEnabled ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
            var watchdog = idle is not null ? new IdleWatchdog(_transport.TimeProvider, _options.IdleTimeout, idle) : null;
            var readToken = idle?.Token ?? token;
            try
            {
                Action? onActivity = watchdog is not null ? watchdog.Touch : null;
                using var reader = new ServerSentEventReader(connection.Stream, onActivity, _options.MaxEventBytes);
                while (stop == StreamStop.Reconnect)
                {
                    ServerSentEvent received;
                    if (!reader.TryReadNext(out received, out var syncOutcome))
                    {
                        if (syncOutcome is not null)
                        {
                            var syncRead = ToStep(syncOutcome.Value);
                            if (syncRead.Failure is { } syncFailure)
                            {
                                lastFailure = syncFailure;
                                endedTooLarge = syncRead.TooLarge;
                            }
                            break;
                        }
                        var outcome = await reader.ContinueReadAsync(readToken).ConfigureAwait(false);
                        if (outcome is ServerSentEvent asyncEvent)
                        {
                            received = asyncEvent;
                        }
                        else
                        {
                            var read = ToStep(outcome);
                            if (read.Failure is { } transportFailure)
                            {
                                lastFailure = transportFailure;
                                endedTooLarge = read.TooLarge;
                            }
                            break;
                        }
                    }
                    if (received.RetryMilliseconds is { } ms)
                    {
                        retryDelay = TimeSpan.FromMilliseconds(ms);
                    }
                    var previousEventId = currentEventId;
                    if (received.Id is { Length: > 0 } receivedId)
                    {
                        currentEventId = receivedId;
                        Volatile.Write(ref _lastEventId, receivedId);
                    }
                    stop = Classify(received);
                    if (stop == StreamStop.Shutdown)
                    {
                        break;
                    }
                    if (stop == StreamStop.Terminal)
                    {
                        Finish(new SubscriptionClosed(TerminalReason(received), currentEventId));
                        break;
                    }
                    if (!parse(parser, received, currentEventId, typeInfo, codec, onDeserializationError, out var item, out var parseError) || item is null)
                    {
                        RecordDeserializationError(parseError);
                        continue;
                    }
                    if (lastFailure is not null)
                    {
                        lastFailure = null;
                        RecordError(null);
                    }
                    else if (Volatile.Read(ref _hasError))
                    {
                        RecordError(null);
                    }
                    applied = true;
                    if (isOverflow(item))
                    {
                        if (resyncs)
                        {
                            resync = new ChangeResync(overflowReason(item) ?? string.Empty, previousEventId);
                            currentEventId = null;
                            ResetPosition();
                            stop = StreamStop.Resync;
                            break;
                        }
                        var overflowId = eventIdOf(item);
                        if (overflowId.Length > 0)
                        {
                            currentEventId = overflowId;
                            Volatile.Write(ref _lastEventId, overflowId);
                        }
                        stop = StreamStop.Overflow;
                    }
                    yield return wrapItem(item);
                }
                if (stop != StreamStop.Resync && reader.LastEventId is { Length: > 0 } readerId)
                {
                    currentEventId = readerId;
                    Volatile.Write(ref _lastEventId, readerId);
                }
                if (watchdog is { Fired: true } && !token.IsCancellationRequested)
                {
                    lastFailure = new TransportFailure(
                        string.Create(CultureInfo.InvariantCulture, $"No data or heartbeat received for {_options.IdleTimeout.TotalSeconds:0.#}s; the connection was presumed dead."));
                }
            }
            finally
            {
                watchdog?.Dispose();
                idle?.Dispose();
            }

            await ReleaseConnectionAsync(connection).ConfigureAwait(false);
            if (endedTooLarge)
            {
                oversized = true;
            }
            else if (applied)
            {
                oversized = false;
                attempts = 0;
            }
            if (lastFailure is { } ended)
            {
                RecordError(ended);
            }
            if (stop == StreamStop.Overflow)
            {
                Finish(new SubscriptionClosed(SubscriptionCloseReasons.Overflow, currentEventId));
                yield break;
            }
            if (stop == StreamStop.Terminal)
            {
                yield break;
            }

            SseConnection? fresh = null;
            var delay = Backoff(lastFailure?.RetryAfterSeconds, attempts, retryDelay);
            while (fresh is null)
            {
                if (token.IsCancellationRequested)
                {
                    Finish(Cancelled());
                    yield break;
                }
                if (!_options.Reconnect || attempts >= _options.MaxReconnectAttempts)
                {
                    Finish(lastFailure is { } failure ? failure : new SubscriptionClosed(resync is null ? SubscriptionCloseReasons.StreamEnded : SubscriptionCloseReasons.Overflow, currentEventId));
                    yield break;
                }

                attempts++;
                if (!await DelayAsync(delay, token).ConfigureAwait(false)
                    || await ReopenAsync(token).ConfigureAwait(false) is not { } reopened)
                {
                    Finish(Cancelled());
                    yield break;
                }

                var attempt = ToStep(reopened);
                var opened = attempt.Connection;
                if (attempt.Failure is { } rejected)
                {
                    if (rejected.EndsStream)
                    {
                        Finish(rejected);
                        yield break;
                    }
                    lastFailure = rejected;
                    RecordError(rejected);
                    delay = Backoff(rejected.RetryAfterSeconds, attempts, retryDelay);
                }
                fresh = opened;
            }

            var adopted = false;
            lock (_gate)
            {
                if (Volatile.Read(ref _disposeState) == 0)
                {
                    _connection = fresh;
                    adopted = true;
                }
            }
            if (!adopted)
            {
                await fresh.DisposeAsync().ConfigureAwait(false);
                yield break;
            }
            if (!oversized)
            {
                attempts = 0;
            }
            if (resync is { } signal)
            {
                resync = null;
                yield return wrapResync(signal);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return;
        }
        await _disposed.CancelAsync().ConfigureAwait(false);
        SseConnection? connection;
        lock (_gate)
        {
            connection = _connection;
            _connection = null;
            _end ??= new SubscriptionClosed(SubscriptionCloseReasons.Disposed, _lastEventId);
        }
        if (connection is not null)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        _disposed.Dispose();
    }

    internal void RecordDeserializationError(string? message)
    {
        if (message is null)
        {
            return;
        }
        lock (_gate)
        {
            _deserializationError = message;
        }
    }

    internal static async Task<SubscribeChangesOutcome> SubscribeAsync(
        SdkTransport transport,
        ChangeStreamScope scope,
        SubscribeOptions? options,
        CancellationToken cancellationToken)
    {
        var effective = options ?? new SubscribeOptions();
        var connected = await ConnectAsync(transport, scope, effective, cancellationToken).ConfigureAwait(false);
        return connected switch
        {
            SseConnection connection => new ChangeSubscription(transport, scope, effective, connection),
            ApiFailure failure => failure,
        };
    }

    internal static async Task<SseOpenOutcome> ConnectAsync(
        SdkTransport transport,
        ChangeStreamScope scope,
        SubscribeOptions options,
        CancellationToken cancellationToken)
    {
        if (ServerSentEventReader.EventLimitFailure(options.MaxEventBytes, "SubscribeOptions.MaxEventBytes") is { } invalid)
        {
            return (ApiFailure)invalid;
        }
        var attempts = 0;
        while (true)
        {
            var opened = await OpenAsync(transport, scope, options, options.LastEventId, fromNow: false, cancellationToken).ConfigureAwait(false);
            var step = ToStep(opened);
            if (step.Connection is not null || step.Failure is not { } error)
            {
                return opened;
            }
            if (!options.Reconnect || error.EndsStream || attempts >= options.MaxReconnectAttempts || cancellationToken.IsCancellationRequested)
            {
                return error;
            }
            var delay = Backoff(error.RetryAfterSeconds, attempts, options.ReconnectDelay);
            attempts++;
            try
            {
                await Task.Delay(delay, transport.TimeProvider, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return error;
            }
        }
    }

    internal static Task<SseOpenOutcome> OpenAsync(
        SdkTransport transport,
        ChangeStreamScope scope,
        SubscribeOptions options,
        string? lastEventId,
        bool fromNow,
        CancellationToken cancellationToken)
    {
        var resume = scope.Resumable && lastEventId is { Length: > 0 };
        IReadOnlyList<KeyValuePair<string, string>> headers = resume
            ? [new(CollectionClient.LastEventIdHeader, lastEventId!)]
            : [];
        var afterSeq = !scope.Resumable || resume || fromNow || options.AfterSeq is not { } seq
            ? null
            : seq.ToString(CultureInfo.InvariantCulture);
        var path = SdkPath.WithQuery(
            scope.EventsPath,
            ("afterSeq", afterSeq),
            ("events", SdkPath.Join(options.Events)),
            ("documentId", options.DocumentId),
            ("maxEventBytes", options.MaxEventBytes.ToString(CultureInfo.InvariantCulture)));
        return transport.SendStreamAsync<SseOpenOutcome>(
            HttpMethod.Get,
            path,
            CollectionClient.EventStreamMediaType,
            headers,
            static (response, stream) => new SseConnection(response, stream),
            cancellationToken);
    }

    private async Task<SseOpenOutcome?> ReopenAsync(CancellationToken cancellationToken)
    {
        try
        {
            bool fromNow;
            lock (_gate)
            {
                fromNow = _fromNow;
            }
            return await OpenAsync(_transport, _scope, _options, LastEventId, fromNow, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static StreamStop Classify(ServerSentEvent received)
    {
        var type = received.EventType;
        if (type.Length is not (6 or 7 or 8))
        {
            return StreamStop.Reconnect;
        }
        return type switch
        {
            ChangeEventTypes.Shutdown => StreamStop.Shutdown,
            ChangeEventTypes.Revoked or ChangeEventTypes.Closed => StreamStop.Terminal,
            _ => StreamStop.Reconnect,
        };
    }

    private static string TerminalReason(ServerSentEvent received) =>
        ServerSentEventReader.TerminationReason(received);

    private SubscriptionClosed Cancelled() => new(SubscriptionCloseReasons.Cancelled, LastEventId);

    private SseConnection? CurrentConnection()
    {
        lock (_gate)
        {
            return _connection;
        }
    }

    private void ResetPosition()
    {
        Volatile.Write(ref _lastEventId, null);
        lock (_gate)
        {
            _fromNow = true;
        }
    }

    private void RecordError(ApiFailure? error)
    {
        lock (_gate)
        {
            _error = error;
            Volatile.Write(ref _hasError, error is not null);
        }
    }

    private void Finish(SubscriptionEnd end)
    {
        lock (_gate)
        {
            _end ??= end;
        }
    }

    private async ValueTask ReleaseConnectionAsync(SseConnection connection)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_connection, connection))
            {
                _connection = null;
            }
        }
        await connection.DisposeAsync().ConfigureAwait(false);
    }

    private static TimeSpan Backoff(int? retryAfterSeconds, int attempts, TimeSpan baseDelay)
    {
        if (baseDelay < TimeSpan.Zero)
        {
            baseDelay = TimeSpan.Zero;
        }
        if (retryAfterSeconds is { } seconds and > 0)
        {
            return TimeSpan.FromSeconds(Math.Min(seconds, MaxBackoff.TotalSeconds));
        }
        var factor = Math.Pow(2, Math.Min(attempts, 16));
        var ceiling = Math.Min(baseDelay.TotalMilliseconds * factor, MaxBackoff.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * ceiling);
    }

    private async ValueTask<bool> DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, _transport.TimeProvider, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static ReadStep ToStep(SseReadOutcome outcome) => outcome switch
    {
        ServerSentEvent sse => new ReadStep(sse, null, false),
        SseStreamEnded => new ReadStep(null, null, false),
        SseEventTooLarge tooLarge => new ReadStep(
            null,
            new TransportFailure(ServerSentEventReader.TooLargeMessage(tooLarge.LimitBytes, "SubscribeOptions.MaxEventBytes")) { Code = ApiErrorCodes.EventTooLarge },
            true),
        TransportFailure transport => new ReadStep(null, transport, false),
    };

    private static ParseStep ToStep(ChangeParseOutcome outcome) => outcome switch
    {
        CollectionChangeEvent ok => new ParseStep(ok, null),
        ChangeParseFailed bad => new ParseStep(null, bad.Message),
    };

    private static OpenStep ToStep(SseOpenOutcome outcome) => outcome switch
    {
        SseConnection ok => new OpenStep(ok, null),
        ApiFailure failure => new OpenStep(null, failure),
    };

    private readonly record struct ReadStep(ServerSentEvent? Event, ApiFailure? Failure, bool TooLarge);

    private readonly record struct ParseStep(CollectionChangeEvent? Change, string? Error);

    private readonly record struct OpenStep(SseConnection? Connection, ApiFailure? Failure);

    private enum StreamStop
    {
        Reconnect,
        Shutdown,
        Overflow,
        Resync,
        Terminal,
    }
}
