using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale;

public sealed class TransactionBuilder
{
    private readonly DatabaseClient _database;
    private readonly List<TransactionOperation> _operations = [];

    internal TransactionBuilder(DatabaseClient database) => _database = database;

    public int Count => _operations.Count;

    public TransactionBuilder Create(string collection, JsonElement data, string? id = null) => Add(TransactionOpKind.Create, collection, id, data);

    public TransactionBuilder Create(string collection, JsonObject data, string? id = null) => Create(collection, ToElement(data), id);

    public TransactionBuilder Create(string collection, IReadOnlyDictionary<string, object?> data, string? id = null) =>
        Create(collection, ToElement(data), id);

    public TransactionBuilder Create<TDocument>(string collection, TDocument data, string? id = null) =>
        Create(collection, ToElement(data), id);

    public TransactionBuilder Create<TDocument>(TDocument data, string? id = null) =>
        Create(DatabaseClient.CollectionNameOf<TDocument>(), ToElement(data), id);

    public TransactionBuilder Create<TDocument>(string collection, TDocument data, JsonTypeInfo<TDocument> typeInfo, string? id = null) =>
        Create(collection, ToElement(data, typeInfo), id);

    public TransactionBuilder Update(string collection, string id, JsonElement data) => Add(TransactionOpKind.Update, collection, id, data);

    public TransactionBuilder Update(string collection, string id, JsonObject data) => Update(collection, id, ToElement(data));

    public TransactionBuilder Update(string collection, string id, IReadOnlyDictionary<string, object?> data) =>
        Update(collection, id, ToElement(data));

    public TransactionBuilder Update<TDocument>(string collection, string id, TDocument data) =>
        Update(collection, id, ToElement(data));

    public TransactionBuilder Update<TDocument>(string id, TDocument data) =>
        Update(DatabaseClient.CollectionNameOf<TDocument>(), id, ToElement(data));

    public TransactionBuilder Update<TDocument>(string collection, string id, TDocument data, JsonTypeInfo<TDocument> typeInfo) =>
        Update(collection, id, ToElement(data, typeInfo));

    public TransactionBuilder Upsert(string collection, string id, JsonElement data) => Add(TransactionOpKind.Upsert, collection, id, data);

    public TransactionBuilder Upsert(string collection, string id, JsonObject data) => Upsert(collection, id, ToElement(data));

    public TransactionBuilder Upsert(string collection, string id, IReadOnlyDictionary<string, object?> data) =>
        Upsert(collection, id, ToElement(data));

    public TransactionBuilder Upsert<TDocument>(string collection, string id, TDocument data) =>
        Upsert(collection, id, ToElement(data));

    public TransactionBuilder Upsert<TDocument>(string id, TDocument data) =>
        Upsert(DatabaseClient.CollectionNameOf<TDocument>(), id, ToElement(data));

    public TransactionBuilder Upsert<TDocument>(string collection, string id, TDocument data, JsonTypeInfo<TDocument> typeInfo) =>
        Upsert(collection, id, ToElement(data, typeInfo));

    public TransactionBuilder Delete(string collection, string id) => Add(TransactionOpKind.Delete, collection, id, null);

    public TransactionBuilder Delete<TDocument>(string id) => Delete(DatabaseClient.CollectionNameOf<TDocument>(), id);

    public TransactionBuilder Enqueue(string queue, JsonElement body, QueueSendOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(queue);
        if (MessagingNames.Validate("queue", queue) is { } invalidName)
        {
            throw new ArgumentException(invalidName.Message, nameof(queue));
        }
        var wire = NativeQueueClient.ToWire(body, options, out var failure)
            ?? throw new ArgumentException(failure?.Message ?? "Invalid queue message.", nameof(body));
        return Add(TransactionOpKind.Enqueue, queue, null, JsonSerializer.SerializeToElement(wire, SdkWireJsonContext.Default.QueueSendWire));
    }

    public TransactionBuilder Enqueue<TMessage>(string queue, TMessage body, QueueSendOptions? options = null) =>
        Enqueue(queue, ToElement(body), options);

    public TransactionBuilder Enqueue<TMessage>(string queue, TMessage body, JsonTypeInfo<TMessage> typeInfo, QueueSendOptions? options = null) =>
        Enqueue(queue, ToElement(body, typeInfo), options);

    public TransactionBuilder Enqueue(NativeQueueClient queue, JsonElement body, QueueSendOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(queue);
        return Enqueue(queue.Name, body, options);
    }

    public TransactionBuilder Ack(string queue, string id, string lease)
    {
        ArgumentException.ThrowIfNullOrEmpty(queue);
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentException.ThrowIfNullOrEmpty(lease);
        if (MessagingNames.Validate("queue", queue) is { } invalidName)
        {
            throw new ArgumentException(invalidName.Message, nameof(queue));
        }
        return Add(TransactionOpKind.Ack, queue, id, JsonSerializer.SerializeToElement(new QueueAckDataWire(lease), SdkWireJsonContext.Default.QueueAckDataWire));
    }

    public TransactionBuilder Ack(string queue, QueueLeaseRef lease) => Ack(queue, lease.Id, lease.Lease);

    public TransactionBuilder Ack(NativeQueueClient queue, string id, string lease)
    {
        ArgumentNullException.ThrowIfNull(queue);
        return Ack(queue.Name, id, lease);
    }

    public TransactionBuilder Ack(NativeQueueClient queue, QueueLeaseRef lease)
    {
        ArgumentNullException.ThrowIfNull(queue);
        return Ack(queue.Name, lease.Id, lease.Lease);
    }

    public TransactionRequest ToRequest() => new([.. _operations]);

    public Task<CommitTransactionOutcome> CommitAsync(CancellationToken cancellationToken = default) =>
        _database.CommitTransactionAsync(ToRequest(), cancellationToken);

    private TransactionBuilder Add(TransactionOpKind op, string collection, string? id, JsonElement? data)
    {
        ArgumentException.ThrowIfNullOrEmpty(collection);
        if (id is not null)
        {
            ArgumentException.ThrowIfNullOrEmpty(id);
        }
        _operations.Add(new TransactionOperation(op, collection, id, data));
        return this;
    }

    private JsonElement ToElement<TDocument>(TDocument data)
    {
        if (data is IReadOnlyDictionary<string, object?> fields)
        {
            return SdkDynamicWriter.ToElement(fields);
        }
        var (typeInfo, codec) = TerraScaleCodecRegistry.ResolveWithCodec<TDocument>(_database.Transport.UserJsonOptions);
        return ToElement(data, typeInfo, codec);
    }

    private static JsonElement ToElement(JsonObject data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return JsonSerializer.SerializeToElement(data, SdkWireJsonContext.Default.JsonObject);
    }

    private static JsonElement ToElement(IReadOnlyDictionary<string, object?> data) => SdkDynamicWriter.ToElement(data);

    private static JsonElement ToElement<TDocument>(TDocument data, JsonTypeInfo<TDocument> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        var codec = TerraScaleCodecRegistry.TryGetCodec<TDocument>(out var registered) && ReferenceEquals(registered.TypeInfo, typeInfo)
            ? registered
            : null;
        return ToElement(data, typeInfo, codec);
    }

    private static JsonElement ToElement<TDocument>(
        TDocument data,
        JsonTypeInfo<TDocument> typeInfo,
        ITerraScaleDocumentCodec<TDocument>? codec)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        if (codec is null)
        {
            return JsonSerializer.SerializeToElement(data, typeInfo);
        }
        if (data is null)
        {
            return LiveWire.NullElement;
        }
        var buffer = SdkBuffers.Rent();
        try
        {
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
            {
                Encoder = typeInfo.Options.Encoder,
                Indented = typeInfo.Options.WriteIndented,
                MaxDepth = typeInfo.Options.MaxDepth,
            }))
            {
                codec.Write(writer, data);
            }
            return JsonElement.Parse(buffer.WrittenSpan);
        }
        finally
        {
            SdkBuffers.Return(buffer);
        }
    }
}
