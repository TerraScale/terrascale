using System.Buffers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale;

internal readonly struct TransactionData
{
    private static readonly byte[] s_null = "null"u8.ToArray();

    private readonly byte[]? _json;
    private readonly JsonElement? _element;

    private TransactionData(byte[] json) => _json = json;

    private TransactionData(JsonElement element) => _element = element;

    public bool IsEmpty => _json is null && _element is null;

    public int Length => _json?.Length ?? 0;

    public static implicit operator TransactionData(JsonElement element) => new(element);

    public static TransactionData Of(IReadOnlyDictionary<string, object?> data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var buffer = SdkBuffers.Rent();
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                SdkDynamicWriter.Write(writer, data);
            }
            return new TransactionData(buffer.WrittenSpan.ToArray());
        }
        finally
        {
            SdkBuffers.Return(buffer);
        }
    }

    public static TransactionData Of<TDocument>(
        TDocument data,
        JsonTypeInfo<TDocument> typeInfo,
        ITerraScaleDocumentCodec<TDocument>? codec)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        if (codec is not null && data is null)
        {
            return new TransactionData(s_null);
        }
        var buffer = SdkBuffers.Rent();
        try
        {
            bool complete;
            using (var writer = new Utf8JsonWriter(buffer, SdkTransport.WriterOptions(typeInfo.Options)))
            {
                if (codec is not null)
                {
                    codec.Write(writer, data);
                }
                else
                {
                    JsonSerializer.Serialize(writer, data, typeInfo);
                }
                complete = writer.CurrentDepth == 0 && writer.BytesCommitted + writer.BytesPending > 0;
            }
            return complete ? new TransactionData(buffer.WrittenSpan.ToArray()) : JsonElement.Parse(buffer.WrittenSpan);
        }
        finally
        {
            SdkBuffers.Return(buffer);
        }
    }

    public JsonElement ToElement() => _json is { } json ? JsonElement.Parse(json) : _element.GetValueOrDefault();

    public void WriteTo(Utf8JsonWriter writer)
    {
        if (_json is { } json)
        {
            writer.WriteRawValue(json, skipInputValidation: true);
            return;
        }
        _element.GetValueOrDefault().WriteTo(writer);
    }
}

internal readonly record struct PendingOperation(
    TransactionOpKind Op,
    string Collection,
    string? Id,
    TransactionData Data,
    DateTimeOffset? IfUpdatedAt,
    bool IfExists)
{
    public TransactionOperation ToOperation() => new(Op, Collection, Id, Data.IsEmpty ? null : Data.ToElement())
    {
        IfUpdatedAt = IfUpdatedAt,
        IfExists = IfExists ? true : null,
    };
}

internal static class TransactionContent
{
    private const int OperationOverhead = 96;

    private const int MaxPresizedBody = 4 * 1024 * 1024;

    private static readonly JsonEncodedText s_operations = JsonEncodedText.Encode("operations");
    private static readonly JsonEncodedText s_op = JsonEncodedText.Encode("op");
    private static readonly JsonEncodedText s_collection = JsonEncodedText.Encode("collection");
    private static readonly JsonEncodedText s_id = JsonEncodedText.Encode("id");
    private static readonly JsonEncodedText s_data = JsonEncodedText.Encode("data");
    private static readonly JsonEncodedText s_ifUpdatedAt = JsonEncodedText.Encode("ifUpdatedAt");
    private static readonly JsonEncodedText s_ifExists = JsonEncodedText.Encode("ifExists");
    private static readonly JsonEncodedText s_returnDocuments = JsonEncodedText.Encode("returnDocuments");

    public static HttpContent Create(List<PendingOperation> operations, bool? returnDocuments)
    {
        var pending = CollectionsMarshal.AsSpan(operations);
        long estimate = PooledBufferWriter.DefaultCapacity;
        foreach (ref readonly var operation in pending)
        {
            estimate += operation.Data.Length + OperationOverhead;
        }
        var buffer = new PooledBufferWriter((int)Math.Min(estimate, MaxPresizedBody));
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteStartArray(s_operations);
                foreach (ref readonly var operation in pending)
                {
                    Write(writer, in operation);
                }
                writer.WriteEndArray();
                if (returnDocuments is { } enabled)
                {
                    writer.WriteBoolean(s_returnDocuments, enabled);
                }
                writer.WriteEndObject();
            }
            return new PooledJsonContent(buffer);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    private static void Write(Utf8JsonWriter writer, ref readonly PendingOperation operation)
    {
        writer.WriteStartObject();
        writer.WriteString(s_op, NameOf(operation.Op));
        writer.WriteString(s_collection, operation.Collection);
        if (operation.Id is { } id)
        {
            writer.WriteString(s_id, id);
        }
        if (!operation.Data.IsEmpty)
        {
            writer.WritePropertyName(s_data);
            operation.Data.WriteTo(writer);
        }
        if (operation.IfUpdatedAt is { } version)
        {
            writer.WriteString(s_ifUpdatedAt, version);
        }
        if (operation.IfExists)
        {
            writer.WriteBoolean(s_ifExists, true);
        }
        writer.WriteEndObject();
    }

    private static ReadOnlySpan<byte> NameOf(TransactionOpKind op) => op switch
    {
        TransactionOpKind.Create => "Create"u8,
        TransactionOpKind.Update => "Update"u8,
        TransactionOpKind.Upsert => "Upsert"u8,
        TransactionOpKind.Delete => "Delete"u8,
        TransactionOpKind.Enqueue => "Enqueue"u8,
        TransactionOpKind.Ack => "Ack"u8,
        TransactionOpKind.Publish => "Publish"u8,
        TransactionOpKind.Check => "Check"u8,
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Unknown transaction operation."),
    };
}
