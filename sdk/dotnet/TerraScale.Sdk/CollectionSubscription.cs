using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Sdk;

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

    public string? DeserializationError => Stream.DeserializationError;

    public IAsyncEnumerable<CollectionChangeEvent> ReadAllAsync(CancellationToken cancellationToken = default) =>
        Stream.ReadAllAsync(cancellationToken);

    public ValueTask DisposeAsync() => Stream.DisposeAsync();
}

public sealed class CollectionSubscription<T> : IAsyncDisposable
{
    private readonly JsonTypeInfo<T> _typeInfo;
    private readonly Lock _gate = new();
    private string? _deserializationError;

    internal CollectionSubscription(CollectionSubscription inner, JsonTypeInfo<T> typeInfo)
    {
        Untyped = inner;
        _typeInfo = typeInfo;
    }

    public CollectionSubscription Untyped { get; }

    public string? LastEventId => Untyped.LastEventId;

    public SubscriptionEnd? End => Untyped.End;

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

    public async IAsyncEnumerable<CollectionChangeEvent<T>> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var change in Untyped.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            var (document, error) = Convert(change);
            if (error is not null)
            {
                lock (_gate)
                {
                    _deserializationError = error;
                }
            }
            yield return new CollectionChangeEvent<T>(change, document) { DeserializationError = error };
        }
    }

    public ValueTask DisposeAsync() => Untyped.DisposeAsync();

    private (T? Document, string? Error) Convert(CollectionChangeEvent change)
    {
        if (change.Document is not { } element)
        {
            return (default, null);
        }
        try
        {
            return (element.Deserialize(_typeInfo), null);
        }
        catch (JsonException ex)
        {
            return (default, $"Document '{change.DocumentId}' in event '{change.EventId}' does not match {typeof(T).Name}: {ex.Message}");
        }
        catch (NotSupportedException ex)
        {
            return (default, $"Document '{change.DocumentId}' in event '{change.EventId}' could not be converted to {typeof(T).Name}: {ex.Message}");
        }
    }
}
