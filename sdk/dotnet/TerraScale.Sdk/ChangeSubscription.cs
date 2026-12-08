using System.Globalization;
using System.Runtime.CompilerServices;

namespace TerraScale.Sdk;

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

    public string? LastEventId
    {
        get
        {
            lock (_gate)
            {
                return _lastEventId;
            }
        }
    }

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

    public async IAsyncEnumerable<ChangeStreamEvent> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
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
        ApiFailure? lastFailure = null;
        ChangeResync? resync = null;
        while (CurrentConnection() is { } connection)
        {
            var stop = StreamStop.Reconnect;
            var applied = false;
            var endedTooLarge = false;
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var watchdog = new IdleWatchdog(_transport.TimeProvider, _options.IdleTimeout, idle))
            using (var reader = new ServerSentEventReader(connection.Stream, watchdog.Touch, _options.MaxEventBytes))
            {
                while (stop == StreamStop.Reconnect)
                {
                    SseReadOutcome outcome = await reader.NextAsync(idle.Token).ConfigureAwait(false);
                    var read = ToStep(outcome);
                    var next = read.Event;
                    if (read.Failure is { } transportFailure)
                    {
                        lastFailure = transportFailure;
                        endedTooLarge = read.TooLarge;
                    }
                    if (next is not { } received)
                    {
                        break;
                    }
                    retryDelay = received.RetryMilliseconds is { } ms ? TimeSpan.FromMilliseconds(ms) : retryDelay;
                    var previousEventId = LastEventId;
                    RememberEventId(received.Id);
                    stop = Classify(received);
                    if (stop == StreamStop.Shutdown)
                    {
                        break;
                    }
                    if (stop == StreamStop.Terminal)
                    {
                        Finish(new SubscriptionClosed(TerminalReason(received), LastEventId));
                        break;
                    }
                    var parsed = parser.Parse(received, LastEventId);
                    var step = ToStep(parsed);
                    if (step.Change is not { } item)
                    {
                        RecordDeserializationError(step.Error);
                        continue;
                    }
                    lastFailure = null;
                    applied = true;
                    RecordError(null);
                    if (item.IsOverflow && resyncs)
                    {
                        resync = new ChangeResync(item.OverflowReason ?? string.Empty, previousEventId);
                        ResetPosition();
                        stop = StreamStop.Resync;
                        break;
                    }
                    if (item.IsOverflow)
                    {
                        RememberEventId(item.EventId);
                        stop = StreamStop.Overflow;
                    }
                    yield return item;
                }
                if (stop != StreamStop.Resync)
                {
                    RememberEventId(reader.LastEventId);
                }
                if (watchdog.Fired && !token.IsCancellationRequested)
                {
                    lastFailure = new TransportFailure(
                        string.Create(CultureInfo.InvariantCulture, $"No data or heartbeat received for {_options.IdleTimeout.TotalSeconds:0.#}s; the connection was presumed dead."));
                }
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
                Finish(new SubscriptionClosed(SubscriptionCloseReasons.Overflow, LastEventId));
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
                    Finish(lastFailure is { } failure ? failure : new SubscriptionClosed(resync is null ? SubscriptionCloseReasons.StreamEnded : SubscriptionCloseReasons.Overflow, LastEventId));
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
                yield return signal;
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

    private static StreamStop Classify(ServerSentEvent received) => received.EventType switch
    {
        ChangeEventTypes.Shutdown => StreamStop.Shutdown,
        ChangeEventTypes.Revoked or ChangeEventTypes.Closed => StreamStop.Terminal,
        _ => StreamStop.Reconnect,
    };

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

    private void RememberEventId(string? id)
    {
        if (id is not { Length: > 0 })
        {
            return;
        }
        lock (_gate)
        {
            _lastEventId = id;
        }
    }

    private void ResetPosition()
    {
        lock (_gate)
        {
            _lastEventId = null;
            _fromNow = true;
        }
    }

    private void RecordError(ApiFailure? error)
    {
        lock (_gate)
        {
            _error = error;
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
