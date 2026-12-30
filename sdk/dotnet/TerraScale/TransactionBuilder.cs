using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale;

public sealed class TransactionBuilder
{
    private readonly DatabaseClient _database;
    private readonly List<PendingOperation> _operations = [];
    private bool? _returnDocuments;

    internal TransactionBuilder(DatabaseClient database) => _database = database;

    public int Count => _operations.Count;

    public TransactionBuilder Create(string collection, JsonElement data, string? id = null) => Add(TransactionOpKind.Create, collection, id, data);

    public TransactionBuilder Create(string collection, JsonObject data, string? id = null) => Add(TransactionOpKind.Create, collection, id, ToData(data));

    public TransactionBuilder Create(string collection, IReadOnlyDictionary<string, object?> data, string? id = null) =>
        Add(TransactionOpKind.Create, collection, id, ToData(data));

    public TransactionBuilder Create<TDocument>(string collection, TDocument data, string? id = null) =>
        Add(TransactionOpKind.Create, collection, id, ToData(data));

    public TransactionBuilder Create<TDocument>(TDocument data, string? id = null) =>
        Add(TransactionOpKind.Create, DatabaseClient.CollectionNameOf<TDocument>(), id, ToData(data));

    public TransactionBuilder Create<TDocument>(string collection, TDocument data, JsonTypeInfo<TDocument> typeInfo, string? id = null) =>
        Add(TransactionOpKind.Create, collection, id, ToData(data, typeInfo));

    public TransactionBuilder Update(string collection, string id, JsonElement data) => Add(TransactionOpKind.Update, collection, id, data);

    public TransactionBuilder Update(string collection, string id, JsonObject data) => Add(TransactionOpKind.Update, collection, id, ToData(data));

    public TransactionBuilder Update(string collection, string id, IReadOnlyDictionary<string, object?> data) =>
        Add(TransactionOpKind.Update, collection, id, ToData(data));

    public TransactionBuilder Update<TDocument>(string collection, string id, TDocument data) =>
        Add(TransactionOpKind.Update, collection, id, ToData(data));

    public TransactionBuilder Update<TDocument>(string id, TDocument data) =>
        Add(TransactionOpKind.Update, DatabaseClient.CollectionNameOf<TDocument>(), id, ToData(data));

    public TransactionBuilder Update<TDocument>(string collection, string id, TDocument data, JsonTypeInfo<TDocument> typeInfo) =>
        Add(TransactionOpKind.Update, collection, id, ToData(data, typeInfo));

    public TransactionBuilder Update(string collection, string id, JsonElement data, DateTimeOffset ifUpdatedAt) =>
        AddGuarded(TransactionOpKind.Update, collection, id, data, ifUpdatedAt);

    public TransactionBuilder Update(string collection, string id, JsonObject data, DateTimeOffset ifUpdatedAt) =>
        AddGuarded(TransactionOpKind.Update, collection, id, ToData(data), ifUpdatedAt);

    public TransactionBuilder Update(string collection, string id, IReadOnlyDictionary<string, object?> data, DateTimeOffset ifUpdatedAt) =>
        AddGuarded(TransactionOpKind.Update, collection, id, ToData(data), ifUpdatedAt);

    public TransactionBuilder Update<TDocument>(string collection, string id, TDocument data, DateTimeOffset ifUpdatedAt) =>
        AddGuarded(TransactionOpKind.Update, collection, id, ToData(data), ifUpdatedAt);

    public TransactionBuilder Update<TDocument>(string id, TDocument data, DateTimeOffset ifUpdatedAt) =>
        AddGuarded(TransactionOpKind.Update, DatabaseClient.CollectionNameOf<TDocument>(), id, ToData(data), ifUpdatedAt);

    public TransactionBuilder Update<TDocument>(string collection, string id, TDocument data, JsonTypeInfo<TDocument> typeInfo, DateTimeOffset ifUpdatedAt) =>
        AddGuarded(TransactionOpKind.Update, collection, id, ToData(data, typeInfo), ifUpdatedAt);

    public TransactionBuilder Upsert(string collection, string id, JsonElement data) => Add(TransactionOpKind.Upsert, collection, id, data);

    public TransactionBuilder Upsert(string collection, string id, JsonObject data) => Add(TransactionOpKind.Upsert, collection, id, ToData(data));

    public TransactionBuilder Upsert(string collection, string id, IReadOnlyDictionary<string, object?> data) =>
        Add(TransactionOpKind.Upsert, collection, id, ToData(data));

    public TransactionBuilder Upsert<TDocument>(string collection, string id, TDocument data) =>
        Add(TransactionOpKind.Upsert, collection, id, ToData(data));

    public TransactionBuilder Upsert<TDocument>(string id, TDocument data) =>
        Add(TransactionOpKind.Upsert, DatabaseClient.CollectionNameOf<TDocument>(), id, ToData(data));

    public TransactionBuilder Upsert<TDocument>(string collection, string id, TDocument data, JsonTypeInfo<TDocument> typeInfo) =>
        Add(TransactionOpKind.Upsert, collection, id, ToData(data, typeInfo));

    public TransactionBuilder Upsert(string collection, string id, JsonElement data, DateTimeOffset ifUpdatedAt) =>
        AddGuarded(TransactionOpKind.Upsert, collection, id, data, ifUpdatedAt);

    public TransactionBuilder Upsert(string collection, string id, JsonObject data, DateTimeOffset ifUpdatedAt) =>
        AddGuarded(TransactionOpKind.Upsert, collection, id, ToData(data), ifUpdatedAt);

    public TransactionBuilder Upsert(string collection, string id, IReadOnlyDictionary<string, object?> data, DateTimeOffset ifUpdatedAt) =>
        AddGuarded(TransactionOpKind.Upsert, collection, id, ToData(data), ifUpdatedAt);

    public TransactionBuilder Upsert<TDocument>(string collection, string id, TDocument data, DateTimeOffset ifUpdatedAt) =>
        AddGuarded(TransactionOpKind.Upsert, collection, id, ToData(data), ifUpdatedAt);

    public TransactionBuilder Upsert<TDocument>(string id, TDocument data, DateTimeOffset ifUpdatedAt) =>
        AddGuarded(TransactionOpKind.Upsert, DatabaseClient.CollectionNameOf<TDocument>(), id, ToData(data), ifUpdatedAt);

    public TransactionBuilder Upsert<TDocument>(string collection, string id, TDocument data, JsonTypeInfo<TDocument> typeInfo, DateTimeOffset ifUpdatedAt) =>
        AddGuarded(TransactionOpKind.Upsert, collection, id, ToData(data, typeInfo), ifUpdatedAt);

    public TransactionBuilder Delete(string collection, string id) => Add(TransactionOpKind.Delete, collection, id, default(TransactionData));

    public TransactionBuilder Delete<TDocument>(string id) => Delete(DatabaseClient.CollectionNameOf<TDocument>(), id);

    public TransactionBuilder Delete(string collection, string id, bool ifExists) =>
        Add(TransactionOpKind.Delete, collection, id, default(TransactionData), ifExists: ifExists);

    public TransactionBuilder Delete(string collection, string id, DateTimeOffset ifUpdatedAt, bool ifExists = false) =>
        AddGuarded(TransactionOpKind.Delete, collection, id, default(TransactionData), ifUpdatedAt, ifExists);

    public TransactionBuilder Delete<TDocument>(string id, bool ifExists) =>
        Delete(DatabaseClient.CollectionNameOf<TDocument>(), id, ifExists);

    public TransactionBuilder Delete<TDocument>(string id, DateTimeOffset ifUpdatedAt, bool ifExists = false) =>
        Delete(DatabaseClient.CollectionNameOf<TDocument>(), id, ifUpdatedAt, ifExists);

    public TransactionBuilder Check(string collection, string id, DateTimeOffset ifUpdatedAt) =>
        AddGuarded(TransactionOpKind.Check, collection, id, default(TransactionData), ifUpdatedAt);

    public TransactionBuilder Check<TDocument>(string id, DateTimeOffset ifUpdatedAt) =>
        Check(DatabaseClient.CollectionNameOf<TDocument>(), id, ifUpdatedAt);

    public TransactionBuilder ReturnDocuments(bool enabled = true)
    {
        _returnDocuments = enabled;
        return this;
    }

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
        Enqueue(queue, ToData(body).ToElement(), options);

    public TransactionBuilder Enqueue<TMessage>(string queue, TMessage body, JsonTypeInfo<TMessage> typeInfo, QueueSendOptions? options = null) =>
        Enqueue(queue, ToData(body, typeInfo).ToElement(), options);

    public TransactionBuilder Enqueue(NativeQueueClient queue, JsonElement body, QueueSendOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(queue);
        return Enqueue(queue.Name, body, options);
    }

    public TransactionBuilder Publish(string topic, JsonElement body, QueueSendOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(topic);
        if (MessagingNames.Validate("topic", topic) is { } invalidName)
        {
            throw new ArgumentException(invalidName.Message, nameof(topic));
        }
        var wire = NativeQueueClient.ToWire(body, options, out var failure)
            ?? throw new ArgumentException(failure?.Message ?? "Invalid topic message.", nameof(body));
        return Add(TransactionOpKind.Publish, topic, null, JsonSerializer.SerializeToElement(wire, SdkWireJsonContext.Default.QueueSendWire));
    }

    public TransactionBuilder Publish<TMessage>(string topic, TMessage body, QueueSendOptions? options = null) =>
        Publish(topic, ToData(body).ToElement(), options);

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

    public TransactionRequest ToRequest()
    {
        var operations = new TransactionOperation[_operations.Count];
        for (var i = 0; i < operations.Length; i++)
        {
            operations[i] = _operations[i].ToOperation();
        }
        return new TransactionRequest(operations) { ReturnDocuments = _returnDocuments };
    }

    public Task<CommitTransactionOutcome> CommitAsync(CancellationToken cancellationToken = default) =>
        _database.SendTransactionAsync(TransactionContent.Create(_operations, _returnDocuments), cancellationToken);

    private TransactionBuilder AddGuarded(
        TransactionOpKind op,
        string collection,
        string id,
        TransactionData data,
        DateTimeOffset ifUpdatedAt,
        bool ifExists = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentOutOfRangeException.ThrowIfEqual(ifUpdatedAt, default);
        return Add(op, collection, id, data, ifUpdatedAt, ifExists);
    }

    private TransactionBuilder Add(
        TransactionOpKind op,
        string collection,
        string? id,
        TransactionData data,
        DateTimeOffset? ifUpdatedAt = null,
        bool ifExists = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(collection);
        if (id is not null)
        {
            ArgumentException.ThrowIfNullOrEmpty(id);
        }
        _operations.Add(new PendingOperation(op, collection, id, data, ifUpdatedAt, ifExists));
        return this;
    }

    private TransactionData ToData<TDocument>(TDocument data)
    {
        if (data is IReadOnlyDictionary<string, object?> fields)
        {
            return SdkDynamicWriter.ToElement(fields);
        }
        var (typeInfo, codec) = TerraScaleCodecRegistry.ResolveWithCodec<TDocument>(_database.Transport.UserJsonOptions);
        return TransactionData.Of(data, typeInfo, codec);
    }

    private static TransactionData ToData(JsonObject data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return TransactionData.Of(data, SdkWireJsonContext.Default.JsonObject, null);
    }

    private static TransactionData ToData(IReadOnlyDictionary<string, object?> data) => TransactionData.Of(data);

    private static TransactionData ToData<TDocument>(TDocument data, JsonTypeInfo<TDocument> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        var codec = TerraScaleCodecRegistry.TryGetCodec<TDocument>(out var registered) && ReferenceEquals(registered.TypeInfo, typeInfo)
            ? registered
            : null;
        return TransactionData.Of(data, typeInfo, codec);
    }
}
