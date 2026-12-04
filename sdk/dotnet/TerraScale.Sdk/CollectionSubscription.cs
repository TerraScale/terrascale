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
            using var reader = new ServerSentEventReader(connection.Stream);
            var ended = false;
            while (!ended)
            {
                var next = await reader.NextAsync(token).ConfigureAwait(false);
                switch (next)
                {
                    case ServerSentEvent sse:
                        retryDelay = sse.RetryMilliseconds is { } ms ? TimeSpan.FromMilliseconds(ms) : retryDelay;
                        RememberEventId(sse.Id);
                        if (ServerSentEventReader.ToChangeEvent(sse, LastEventId) is { } change)
                        {
                            attempts = 0;
                            yield return change;
                        }
                        break;
                    case SseStreamEnded:
                        ended = true;
                        break;
                    case TransportFailure:
                        ended = true;
                        break;
                }
            }

            await ReleaseConnectionAsync(connection).ConfigureAwait(false);
            if (token.IsCancellationRequested || !_options.Reconnect || attempts >= _options.MaxReconnectAttempts)
            {
                Finish(new SubscriptionClosed(token.IsCancellationRequested ? "cancelled" : "stream_ended", LastEventId));
                yield break;
            }

            attempts++;
            if (!await DelayAsync(retryDelay, token).ConfigureAwait(false))
            {
                Finish(new SubscriptionClosed("cancelled", LastEventId));
                yield break;
            }

            var reopened = await _collection.OpenEventsAsync(_options, LastEventId, token).ConfigureAwait(false);
            switch (reopened)
            {
                case SseConnection fresh:
                    lock (_gate)
                    {
                        _connection = fresh;
                    }
                    break;
                case ApiFailure failure:
                    Finish(failure);
                    yield break;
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
