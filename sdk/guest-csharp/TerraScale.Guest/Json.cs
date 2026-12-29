using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Guest;

public readonly struct JsonValue
{
    private readonly object? value;
    private readonly Action<Utf8JsonWriter>? writerAction;

    private JsonValue(object? value, Action<Utf8JsonWriter>? writerAction = null)
    {
        this.value = value;
        this.writerAction = writerAction;
    }

    public static JsonValue Null => new(null);
    public static JsonValue Custom(Action<Utf8JsonWriter> write) => new(null, write);
    public static JsonValue Element(JsonElement element) => new(element);

    public static implicit operator JsonValue(string? value) => new(value);
    public static implicit operator JsonValue(int value) => new((long)value);
    public static implicit operator JsonValue(long value) => new(value);
    public static implicit operator JsonValue(double value) => new(value);
    public static implicit operator JsonValue(decimal value) => new(value);
    public static implicit operator JsonValue(bool value) => new(value);
    public static implicit operator JsonValue(JsonElement value) => new(value);

    public void WriteTo(Utf8JsonWriter writer)
    {
        if (writerAction is not null)
        {
            writerAction(writer);
            return;
        }

        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string text:
                writer.WriteStringValue(text);
                break;
            case long integer:
                writer.WriteNumberValue(integer);
                break;
            case double floating:
                writer.WriteNumberValue(floating);
                break;
            case decimal dec:
                writer.WriteNumberValue(dec);
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case JsonElement element:
                if (element.ValueKind == JsonValueKind.Undefined)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    element.WriteTo(writer);
                }

                break;
            default:
                writer.WriteNullValue();
                break;
        }
    }
}

public static class GuestJson
{
    public static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 40,
    };

    public static byte[] WriteBytes(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using var writer = new Utf8JsonWriter(buffer);
        write(writer);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    public static string WriteString(Action<Utf8JsonWriter> write) =>
        Encoding.UTF8.GetString(WriteBytes(write));

    public static byte[] Serialize<T>(T value, JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);

    public static DecodedResult<T> Deserialize<T>(ReadOnlySpan<byte> utf8, JsonTypeInfo<T> typeInfo)
    {
        try
        {
            var result = JsonSerializer.Deserialize(utf8, typeInfo);
            return result is null
                ? HostError.Invalid("JSON payload decoded to null.")
                : result;
        }
        catch (JsonException ex)
        {
            return HostError.Invalid(ex.Message);
        }
    }

    public static DecodedResult<T> Deserialize<T>(JsonElement element, JsonTypeInfo<T> typeInfo)
    {
        try
        {
            var result = JsonSerializer.Deserialize(element, typeInfo);
            return result is null
                ? HostError.Invalid("JSON element decoded to null.")
                : result;
        }
        catch (JsonException ex)
        {
            return HostError.Invalid(ex.Message);
        }
    }

    public static void WriteObject(Utf8JsonWriter writer, params (string Name, JsonValue Value)[] fields)
    {
        writer.WriteStartObject();
        foreach (var (name, val) in fields)
        {
            writer.WritePropertyName(name);
            val.WriteTo(writer);
        }

        writer.WriteEndObject();
    }

    public static string GetString(JsonElement obj, string name, string fallback = "") =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(name, out var prop)
        && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? fallback
            : fallback;

    public static string? GetOptionalString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(name, out var prop)
        && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    public static int GetInt32(JsonElement obj, string name, int fallback = 0) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(name, out var prop)
        && prop.ValueKind == JsonValueKind.Number
        && prop.TryGetInt32(out var value)
            ? value
            : fallback;

    public static long GetInt64(JsonElement obj, string name, long fallback = 0) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(name, out var prop)
        && prop.ValueKind == JsonValueKind.Number
        && prop.TryGetInt64(out var value)
            ? value
            : fallback;

    public static long? GetOptionalInt64(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(name, out var prop)
        && prop.ValueKind == JsonValueKind.Number
        && prop.TryGetInt64(out var value)
            ? value
            : null;

    public static bool GetBool(JsonElement obj, string name, bool fallback = false) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(name, out var prop)
        && prop.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? prop.GetBoolean()
            : fallback;

    public static JsonElement GetElement(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var prop)
            ? prop.Clone()
            : default;

    public static void WriteRawJson(Utf8JsonWriter writer, string json)
    {
        using var doc = JsonDocument.Parse(json, DocumentOptions);
        doc.RootElement.WriteTo(writer);
    }
}
