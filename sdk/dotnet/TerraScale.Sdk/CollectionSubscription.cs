using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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

    public async IAsyncEnumerable<ChangeStreamEvent<T>> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var item in Untyped.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return Typed(item);
        }
    }

    public ValueTask DisposeAsync() => Untyped.DisposeAsync();

    private ChangeStreamEvent<T> Typed(ChangeStreamEvent item) => item switch
    {
        CollectionChangeEvent change => Typed(change),
        ChangeResync resync => resync,
    };

    private CollectionChangeEvent<T> Typed(CollectionChangeEvent change)
    {
        var (document, error) = Convert(change);
        if (error is not null)
        {
            lock (_gate)
            {
                _deserializationError = error;
            }
        }
        return new CollectionChangeEvent<T>(change, document) { DeserializationError = error };
    }

    private (T? Document, string? Error) Convert(CollectionChangeEvent change)
    {
        if (change.Document is not { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } element)
        {
            return (default, null);
        }
        try
        {
            return (TypedDocumentReader.ReadValue(JsonMarshal.GetRawUtf8Value(element), _typeInfo, _codec), null);
        }
        catch (JsonException ex)
        {
            return (default, $"Document '{change.DocumentId}' in event '{change.EventId}' does not match {typeof(T).Name}: {ex.Message}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (default, $"Document '{change.DocumentId}' in event '{change.EventId}' could not be converted to {typeof(T).Name}: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
