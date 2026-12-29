using System.Text.Json.Serialization.Metadata;

namespace TerraScale;

public sealed class CollectionSubscription : IAsyncDisposable
{
    private readonly CollectionClient _collection;

    internal CollectionSubscription(CollectionClient collection, ChangeSubscription stream)
    {
        _collection = collection;
        Stream = stream;
    }

    public ChangeSubscription Stream { get; }

    public string Database => _collection.Database.Name;

    public string Collection => _collection.Name;

    public string? LastEventId => Stream.LastEventId;

    public SubscriptionEnd? End => Stream.End;

    public ApiFailure? Error => Stream.Error;

    public string? DeserializationError => Stream.DeserializationError;

    public IAsyncEnumerable<ChangeStreamEvent> ReadAllAsync(CancellationToken cancellationToken = default) =>
        Stream.ReadAllAsync(cancellationToken);

    public ValueTask DisposeAsync() => Stream.DisposeAsync();
}

public sealed class CollectionSubscription<T> : IAsyncDisposable
{
    private readonly JsonTypeInfo<T> _typeInfo;
    private readonly ITerraScaleDocumentCodec<T>? _codec;
    private readonly Lock _gate = new();
    private string? _deserializationError;

    internal CollectionSubscription(CollectionSubscription inner, JsonTypeInfo<T> typeInfo, ITerraScaleDocumentCodec<T>? codec = null)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        Untyped = inner;
        _typeInfo = typeInfo;
        _codec = codec;
    }

    public CollectionSubscription Untyped { get; }

    public string? LastEventId => Untyped.LastEventId;

    public SubscriptionEnd? End => Untyped.End;

    public ApiFailure? Error => Untyped.Error;

    public string? DeserializationError
    {
        get
        {
            lock (_gate)
            {
                return _deserializationError ?? Untyped.DeserializationError;
            }
        }
    }

    public IAsyncEnumerable<ChangeStreamEvent<T>> ReadAllAsync(CancellationToken cancellationToken = default) =>
        Untyped.Stream.ReadAllTypedAsync(_typeInfo, _codec, RecordDeserializationError, cancellationToken);

    private void RecordDeserializationError(string? error)
    {
        if (error is null)
        {
            return;
        }
        lock (_gate)
        {
            _deserializationError = error;
        }
    }

    public ValueTask DisposeAsync() => Untyped.DisposeAsync();
}
