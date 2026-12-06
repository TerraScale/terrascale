using System.Collections;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Sdk;

internal readonly union PatchContentOutcome(HttpContent, ApiFailure);

internal static class SdkDynamicWriter
{
    private const int MaxDepth = 64;

    private const string UnsetRequiresObject = "Unset requires the patch body to be a JSON object.";

    private const string UnsetFieldEmpty = "Unset field names must be non-empty.";

    public static HttpContent Content(IReadOnlyDictionary<string, object?> document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return SdkTransport.WriteJson(writer => WriteObject(writer, document, 0));
    }

    public static JsonElement ToElement(IReadOnlyDictionary<string, object?> document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var buffer = SdkBuffers.Rent();
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                WriteObject(writer, document, 0);
            }
            var reader = new Utf8JsonReader(buffer.WrittenSpan);
            return JsonElement.ParseValue(ref reader);
        }
        finally
        {
            SdkBuffers.Return(buffer);
        }
    }

    public static void Write(Utf8JsonWriter writer, IReadOnlyDictionary<string, object?> document)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(document);
        WriteObject(writer, document, 0);
    }

    public static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        ArgumentNullException.ThrowIfNull(writer);
        WriteValue(writer, value, 0);
    }

    public static PatchContentOutcome PatchContent(JsonElement changes, IReadOnlyList<string>? unset)
    {
        if (unset is not { Count: > 0 })
        {
            return Success(SdkTransport.Json(changes, SdkWireJsonContext.Default.JsonElement));
        }
        if (ValidateUnset(unset) is { } invalid)
        {
            return invalid;
        }
        if (changes.ValueKind != JsonValueKind.Object)
        {
            return Failure(UnsetRequiresObject);
        }
        return Success(SdkTransport.WriteJson(writer => WriteRawObjectWithUnset(writer, JsonMarshal.GetRawUtf8Value(changes), unset)));
    }

    public static PatchContentOutcome PatchContent(JsonObject changes, IReadOnlyList<string>? unset)
    {
        ArgumentNullException.ThrowIfNull(changes);
        if (unset is not { Count: > 0 })
        {
            return Success(SdkTransport.Json(changes, SdkWireJsonContext.Default.JsonObject));
        }
        if (ValidateUnset(unset) is { } invalid)
        {
            return invalid;
        }
        return Success(SdkTransport.WriteJson(writer =>
        {
            JsonArray? existing = null;
            writer.WriteStartObject();
            foreach (var (name, node) in changes)
            {
                if (IsUnsetKey(name))
                {
                    existing = node as JsonArray;
                    continue;
                }
                writer.WritePropertyName(name);
                WriteNode(writer, node);
            }
            writer.WritePropertyName(DocumentPatch.UnsetKey);
            writer.WriteStartArray();
            if (existing is not null)
            {
                foreach (var item in existing)
                {
                    WriteNode(writer, item);
                }
            }
            WriteFields(writer, unset);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }));
    }

    public static PatchContentOutcome PatchContent(IReadOnlyDictionary<string, object?> changes, IReadOnlyList<string>? unset)
    {
        ArgumentNullException.ThrowIfNull(changes);
        if (unset is not { Count: > 0 })
        {
            return Success(Content(changes));
        }
        if (ValidateUnset(unset) is { } invalid)
        {
            return invalid;
        }
        return Success(SdkTransport.WriteJson(writer =>
        {
            object? existing = null;
            writer.WriteStartObject();
            foreach (var (name, value) in changes)
            {
                ArgumentNullException.ThrowIfNull(name, nameof(changes));
                if (IsUnsetKey(name))
                {
                    existing = value;
                    continue;
                }
                writer.WritePropertyName(name);
                WriteValue(writer, value, 1);
            }
            writer.WritePropertyName(DocumentPatch.UnsetKey);
            writer.WriteStartArray();
            if (existing is JsonElement { ValueKind: JsonValueKind.Array } array)
            {
                foreach (var item in array.EnumerateArray())
                {
                    item.WriteTo(writer);
                }
            }
            else if (existing is JsonArray nodes)
            {
                foreach (var node in nodes)
                {
                    WriteNode(writer, node);
                }
            }
            else if (existing is IEnumerable items and not string and not JsonNode and not IDictionary and not IReadOnlyDictionary<string, object?>)
            {
                foreach (var item in items)
                {
                    WriteValue(writer, item, 2);
                }
            }
            WriteFields(writer, unset);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }));
    }

    public static PatchContentOutcome PatchContent<T>(
        T changes,
        JsonTypeInfo<T> typeInfo,
        ITerraScaleDocumentCodec<T>? codec,
        IReadOnlyList<string>? unset)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        if (unset is not { Count: > 0 })
        {
            return Success(SdkTransport.Json(changes, typeInfo, codec));
        }
        if (ValidateUnset(unset) is { } invalid)
        {
            return invalid;
        }
        var buffer = SdkBuffers.Rent();
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                if (codec is not null)
                {
                    codec.Write(writer, changes);
                }
                else
                {
                    JsonSerializer.Serialize(writer, changes, typeInfo);
                }
            }
            var raw = buffer.WrittenMemory;
            if (!StartsWithObject(raw.Span))
            {
                return Failure(UnsetRequiresObject);
            }
            return Success(SdkTransport.WriteJson(writer => WriteRawObjectWithUnset(writer, raw.Span, unset)));
        }
        finally
        {
            SdkBuffers.Return(buffer);
        }
    }

    private static PatchContentOutcome Success(HttpContent content) => content;

    private static PatchContentOutcome Failure(string message) =>
        (ApiFailure)new ValidationFailed(ApiErrorCodes.ValidationError, message);

    private static PatchContentOutcome? ValidateUnset(IReadOnlyList<string> unset)
    {
        foreach (var field in unset)
        {
            if (field is not { Length: > 0 })
            {
                return Failure(UnsetFieldEmpty);
            }
        }
        return null;
    }

    private static bool IsUnsetKey(string name) => string.Equals(name, DocumentPatch.UnsetKey, StringComparison.Ordinal);

    private static bool StartsWithObject(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8);
        return reader.Read() && reader.TokenType == JsonTokenType.StartObject;
    }

    private static void WriteFields(Utf8JsonWriter writer, IReadOnlyList<string> fields)
    {
        foreach (var field in fields)
        {
            writer.WriteStringValue(field);
        }
    }

    private static void WriteRawObjectWithUnset(Utf8JsonWriter writer, ReadOnlySpan<byte> utf8, IReadOnlyList<string> unset)
    {
        var reader = new Utf8JsonReader(utf8);
        _ = reader.Read();
        writer.WriteStartObject();
        var existingStart = -1;
        var existingEnd = -1;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var isUnset = reader.ValueTextEquals(DocumentPatch.UnsetKey);
            if (!isUnset)
            {
                if (reader.ValueIsEscaped)
                {
                    writer.WritePropertyName(reader.GetString()!);
                }
                else
                {
                    writer.WritePropertyName(reader.ValueSpan);
                }
            }
            reader.Read();
            var start = checked((int)reader.TokenStartIndex);
            var isArray = reader.TokenType == JsonTokenType.StartArray;
            reader.Skip();
            var end = checked((int)reader.BytesConsumed);
            if (isUnset)
            {
                if (isArray)
                {
                    existingStart = start;
                    existingEnd = end;
                }
                continue;
            }
            writer.WriteRawValue(utf8[start..end], skipInputValidation: true);
        }
        writer.WritePropertyName(DocumentPatch.UnsetKey);
        writer.WriteStartArray();
        if (existingStart >= 0)
        {
            var items = new Utf8JsonReader(utf8[existingStart..existingEnd]);
            _ = items.Read();
            while (items.Read() && items.TokenType != JsonTokenType.EndArray)
            {
                var start = checked((int)items.TokenStartIndex);
                items.Skip();
                var end = checked((int)items.BytesConsumed);
                writer.WriteRawValue(utf8[existingStart..existingEnd][start..end], skipInputValidation: true);
            }
        }
        WriteFields(writer, unset);
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteNode(Utf8JsonWriter writer, JsonNode? node)
    {
        if (node is null)
        {
            writer.WriteNullValue();
            return;
        }
        node.WriteTo(writer);
    }

    private static void WriteObject(Utf8JsonWriter writer, IReadOnlyDictionary<string, object?> document, int depth)
    {
        EnsureDepth(depth);
        writer.WriteStartObject();
        foreach (var (name, value) in document)
        {
            ArgumentNullException.ThrowIfNull(name, nameof(document));
            writer.WritePropertyName(name);
            WriteValue(writer, value, depth + 1);
        }
        writer.WriteEndObject();
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value, int depth)
    {
        EnsureDepth(depth);
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                return;
            case string text:
                writer.WriteStringValue(text);
                return;
            case bool flag:
                writer.WriteBooleanValue(flag);
                return;
            case int number:
                writer.WriteNumberValue(number);
                return;
            case long number:
                writer.WriteNumberValue(number);
                return;
            case double number:
                writer.WriteNumberValue(number);
                return;
            case decimal number:
                writer.WriteNumberValue(number);
                return;
            case float number:
                writer.WriteNumberValue(number);
                return;
            case short number:
                writer.WriteNumberValue(number);
                return;
            case byte number:
                writer.WriteNumberValue(number);
                return;
            case uint number:
                writer.WriteNumberValue(number);
                return;
            case ulong number:
                writer.WriteNumberValue(number);
                return;
            case ushort number:
                writer.WriteNumberValue(number);
                return;
            case sbyte number:
                writer.WriteNumberValue(number);
                return;
            case char character:
                writer.WriteStringValue(new ReadOnlySpan<char>(in character));
                return;
            case DateTimeOffset instant:
                writer.WriteStringValue(instant);
                return;
            case DateTime instant:
                writer.WriteStringValue(instant);
                return;
            case Guid identifier:
                writer.WriteStringValue(identifier);
                return;
            case DateOnly date:
                writer.WriteStringValue(date.ToString("O", CultureInfo.InvariantCulture));
                return;
            case TimeOnly time:
                writer.WriteStringValue(time.ToTimeSpan().ToString("c", CultureInfo.InvariantCulture));
                return;
            case TimeSpan span:
                writer.WriteStringValue(span.ToString("c", CultureInfo.InvariantCulture));
                return;
            case Half number:
                writer.WriteRawValue(number.ToString(CultureInfo.InvariantCulture));
                return;
            case Int128 number:
                writer.WriteRawValue(number.ToString(CultureInfo.InvariantCulture));
                return;
            case UInt128 number:
                writer.WriteRawValue(number.ToString(CultureInfo.InvariantCulture));
                return;
            case Uri uri:
                writer.WriteStringValue(uri.OriginalString);
                return;
            case JsonElement element:
                if (element.ValueKind == JsonValueKind.Undefined)
                {
                    writer.WriteNullValue();
                    return;
                }
                element.WriteTo(writer);
                return;
            case JsonDocument document:
                document.WriteTo(writer);
                return;
            case JsonNode node:
                node.WriteTo(writer);
                return;
            case FilterValue filterValue:
                filterValue.WriteTo(writer);
                return;
            case byte[] bytes:
                writer.WriteBase64StringValue(bytes);
                return;
            case Enum enumValue:
                WriteEnum(writer, enumValue);
                return;
            case IReadOnlyDictionary<string, object?> map:
                WriteObject(writer, map, depth);
                return;
            case IDictionary<string, object?> map:
                WriteMap(writer, map, depth);
                return;
            case IDictionary map:
                WriteLegacyMap(writer, map, depth);
                return;
            case IEnumerable items:
                writer.WriteStartArray();
                foreach (var item in items)
                {
                    WriteValue(writer, item, depth + 1);
                }
                writer.WriteEndArray();
                return;
            default:
                throw new NotSupportedException(
                    $"TerraScale cannot encode a value of type '{value.GetType().FullName}' without reflection. "
                    + "Use Collection<T>() with a [TerraScaleDocument] or [TerraScaleCollection(\"name\")] type, "
                    + "or pass the document as a JsonObject or JsonElement.");
        }
    }

    private static void WriteMap(Utf8JsonWriter writer, IDictionary<string, object?> map, int depth)
    {
        writer.WriteStartObject();
        foreach (var (name, item) in map)
        {
            ArgumentNullException.ThrowIfNull(name, nameof(map));
            writer.WritePropertyName(name);
            WriteValue(writer, item, depth + 1);
        }
        writer.WriteEndObject();
    }

    private static void WriteLegacyMap(Utf8JsonWriter writer, IDictionary map, int depth)
    {
        writer.WriteStartObject();
        var entries = map.GetEnumerator();
        try
        {
            while (entries.MoveNext())
            {
                if (entries.Key is not string name)
                {
                    throw new NotSupportedException(
                        $"TerraScale documents require string keys; found a key of type '{entries.Key.GetType().FullName}'.");
                }
                writer.WritePropertyName(name);
                WriteValue(writer, entries.Value, depth + 1);
            }
        }
        finally
        {
            (entries as IDisposable)?.Dispose();
        }
        writer.WriteEndObject();
    }

    private static void WriteEnum(Utf8JsonWriter writer, Enum value)
    {
        var convertible = (IConvertible)value;
        switch (value.GetTypeCode())
        {
            case TypeCode.UInt64:
                writer.WriteNumberValue(convertible.ToUInt64(null));
                return;
            case TypeCode.Byte:
            case TypeCode.UInt16:
            case TypeCode.UInt32:
            case TypeCode.SByte:
            case TypeCode.Int16:
            case TypeCode.Int32:
            case TypeCode.Int64:
                writer.WriteNumberValue(convertible.ToInt64(null));
                return;
            default:
                throw new NotSupportedException($"Unsupported enum type '{value.GetType().FullName}'.");
        }
    }

    private static void EnsureDepth(int depth)
    {
        if (depth > MaxDepth)
        {
            throw new NotSupportedException($"The document exceeds the maximum nesting depth of {MaxDepth}.");
        }
    }
}
