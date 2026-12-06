using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Sdk;

public sealed record TypedBulkInsertResponse<T>(IReadOnlyList<TypedDocument<T>> Items, int Count);

public readonly union BulkInsertTypedDocumentsOutcome<T>(TypedBulkInsertResponse<T>, ApiFailure) : ISdkOutcome<BulkInsertTypedDocumentsOutcome<T>>
{
    static BulkInsertTypedDocumentsOutcome<T> ISdkOutcome<BulkInsertTypedDocumentsOutcome<T>>.FromFailure(ApiFailure failure) => failure;
}

internal static class BulkInsertContent
{
    public static HttpContent Elements(IReadOnlyList<JsonElement> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        return SdkTransport.WriteJson(writer => Write(writer, documents, static (target, document) => document.WriteTo(target)));
    }

    public static HttpContent Objects(IReadOnlyList<JsonObject> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        return SdkTransport.WriteJson(writer => Write(writer, documents, static (target, document) =>
        {
            if (document is null)
            {
                target.WriteNullValue();
                return;
            }
            document.WriteTo(target);
        }));
    }

    public static HttpContent Dictionaries(IReadOnlyList<IReadOnlyDictionary<string, object?>> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        return SdkTransport.WriteJson(writer => Write(writer, documents, static (target, document) =>
        {
            if (document is null)
            {
                target.WriteNullValue();
                return;
            }
            SdkDynamicWriter.Write(target, document);
        }));
    }

    public static HttpContent Typed<T>(IReadOnlyList<T> documents, JsonTypeInfo<T> typeInfo, ITerraScaleDocumentCodec<T>? codec)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(typeInfo);
        return SdkTransport.WriteJson(typeInfo.Options, writer =>
        {
            writer.WriteStartObject();
            writer.WritePropertyName("documents"u8);
            writer.WriteStartArray();
            foreach (var document in documents)
            {
                if (document is null)
                {
                    writer.WriteNullValue();
                }
                else if (codec is not null)
                {
                    codec.Write(writer, document);
                }
                else
                {
                    JsonSerializer.Serialize(writer, document, typeInfo);
                }
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        });
    }

    private static void Write<TDocument>(Utf8JsonWriter writer, IReadOnlyList<TDocument> documents, Action<Utf8JsonWriter, TDocument> write)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("documents"u8);
        writer.WriteStartArray();
        foreach (var document in documents)
        {
            write(writer, document);
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }
}
