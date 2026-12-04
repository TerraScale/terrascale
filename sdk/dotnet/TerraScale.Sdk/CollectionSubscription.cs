using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Sdk;

public sealed class CollectionSubscription : IAsyncDisposable
{
    private readonly CollectionClient _collection;
    private readonly SubscribeOptions _options;
    private readonly CancellationTokenSource _disposed = new();
    private readonly Lock _gate = new();
    private SseConnection? _connection;
    private string? _lastEventId;
    private SubscriptionEnd? _end;
    private int _reading;

    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    internal CollectionSubscription(CollectionClient collection, SubscribeOptions options, SseConnection connection)
    {
        _collection = collection;
        _options = options;
        _connection = connection;
        _lastEventId = options.LastEventId;
    }

    public string Database => _collection.Database.Name;

    public string Collection => _collection.Name;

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

    public async IAsyncEnumerable<CollectionChangeEvent> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _reading, 1) != 0)
        {
            throw new InvalidOperationException("A collection subscription can only be enumerated once.");
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposed.Token);
        var token = linked.Token;
        var attempts = 0;
        var retryDelay = _options.ReconnectDelay;
        while (CurrentConnection() is { } connection)
        {
            var overflowed = false;
            using (var reader = new ServerSentEventReader(connection.Stream))
            {
                while (!overflowed)
                {
                    var outcome = await reader.NextAsync(token).ConfigureAwait(false);
                    var next = outcome switch
                    {
                        ServerSentEvent sse => (ServerSentEvent?)sse,
                        SseStreamEnded => null,
                        TransportFailure => null,
                    };
                    if (next is not { } received)
                    {
                        break;
                    }
                    retryDelay = received.RetryMilliseconds is { } ms ? TimeSpan.FromMilliseconds(ms) : retryDelay;
                    RememberEventId(received.Id);
                    if (ServerSentEventReader.ToChangeEvent(received, LastEventId) is not { } change)
                    {
                        continue;
                    }
                    if (change.IsOverflow)
                    {
                        RememberEventId(change.EventId);
                        overflowed = true;
                    }
                    else
                    {
                        attempts = 0;
                    }
                    yield return change;
                }
            }

            await ReleaseConnectionAsync(connection).ConfigureAwait(false);
            if (overflowed)
            {
                Finish(new SubscriptionClosed(ChangeEventTypes.Overflow, LastEventId));
                yield break;
            }

            SseConnection? fresh = null;
            var delay = retryDelay;
            while (fresh is null)
            {
                if (token.IsCancellationRequested || !_options.Reconnect || attempts >= _options.MaxReconnectAttempts)
                {
                    Finish(new SubscriptionClosed(token.IsCancellationRequested ? "cancelled" : "stream_ended", LastEventId));
                    yield break;
                }

                attempts++;
                if (!await DelayAsync(delay, token).ConfigureAwait(false))
                {
                    Finish(new SubscriptionClosed("cancelled", LastEventId));
                    yield break;
                }

                var reopened = await _collection.OpenEventsAsync(_options, LastEventId, token).ConfigureAwait(false);
                var step = reopened switch
                {
                    SseConnection opened => new ReconnectStep(opened, null, delay),
                    ApiFailure failure => Classify(failure, attempts, retryDelay, token),
                };
                if (step.Terminal is { } terminal)
                {
                    Finish(terminal);
                    yield break;
                }
                fresh = step.Connection;
                delay = step.NextDelay;
            }

            lock (_gate)
            {
                _connection = fresh;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed.IsCancellationRequested)
        {
            return;
        }
        await _disposed.CancelAsync().ConfigureAwait(false);
        SseConnection? connection;
        lock (_gate)
        {
            connection = _connection;
            _connection = null;
            _end ??= new SubscriptionClosed("disposed", _lastEventId);
        }
        if (connection is not null)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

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

    private ReconnectStep Classify(ApiFailure failure, int attempts, TimeSpan baseDelay, CancellationToken token) =>
        failure.IsRetryable && !token.IsCancellationRequested && attempts < _options.MaxReconnectAttempts
            ? new ReconnectStep(null, null, Backoff(failure.RetryAfterSeconds, attempts, baseDelay))
            : new ReconnectStep(null, failure, baseDelay);

    private static TimeSpan Backoff(int? retryAfterSeconds, int attempts, TimeSpan baseDelay)
    {
        if (retryAfterSeconds is { } seconds and > 0)
        {
            return TimeSpan.FromSeconds(Math.Min(seconds, MaxBackoff.TotalSeconds));
        }
        var factor = Math.Pow(2, Math.Min(attempts, 16));
        var scaled = baseDelay.TotalMilliseconds * factor;
        return TimeSpan.FromMilliseconds(Math.Min(scaled, MaxBackoff.TotalMilliseconds));
    }

    private async ValueTask<bool> DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, _collection.Transport.TimeProvider, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}

internal readonly record struct ReconnectStep(SseConnection? Connection, SubscriptionEnd? Terminal, TimeSpan NextDelay);

public sealed class CollectionSubscription<T> : IAsyncDisposable
{
    private readonly JsonTypeInfo<T> _typeInfo;

    internal CollectionSubscription(CollectionSubscription inner, JsonTypeInfo<T> typeInfo)
    {
        Untyped = inner;
        _typeInfo = typeInfo;
    }

    public CollectionSubscription Untyped { get; }

    public string? LastEventId => Untyped.LastEventId;

    public SubscriptionEnd? End => Untyped.End;

    public async IAsyncEnumerable<CollectionChangeEvent<T>> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var change in Untyped.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return new CollectionChangeEvent<T>(change, Convert(change.Document));
        }
    }

    public ValueTask DisposeAsync() => Untyped.DisposeAsync();

    private T? Convert(JsonElement? document)
    {
        if (document is not { } element)
        {
            return default;
        }
        try
        {
            return element.Deserialize(_typeInfo);
        }
        catch (JsonException)
        {
            return default;
        }
    }
}
