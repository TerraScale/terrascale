using System.Buffers;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Mcp;

internal readonly record struct McpPayload(byte[] Json)
{
    public static McpPayload Create(object value) => new(JsonSerializer.SerializeToUtf8Bytes(value, ServerJson.Options));

    public static McpPayload Tool(object value)
    {
        var output = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(output, McpJson.Options);
        McpJson.WriteTool(writer, value, false);
        writer.Flush();
        return new(output.WrittenSpan.ToArray());
    }
}

internal static class McpJson
{
    internal static readonly JsonWriterOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, SkipValidation = true };

    public static void Write(HttpResponse response, JsonElement id, McpResult result)
    {
        response.ContentType = DirectJson.ContentType;
        switch (result)
        {
            case McpPayload payload:
                WriteCached(response, JsonMarshal.GetRawUtf8Value(id), payload.Json);
                return;
            case McpSuccess ok:
                WriteDynamic(response, id, ok.Data, false, null);
                return;
            case McpFailure failure:
                WriteDynamic(response, id, failure.Data, true, null);
                return;
            case McpInvalid invalid:
                WriteDynamic(response, id, null, false, new McpError(-32602, invalid.Message, 200));
                return;
            case McpError error:
                WriteDynamic(response, id, null, false, error);
                return;
        }
    }

    private static void WriteDynamic(HttpResponse response, JsonElement id, object? value, bool isError, McpError? error)
    {
        using var writer = new Utf8JsonWriter(response.BodyWriter, Options);
        writer.WriteStartObject();
        writer.WriteString("jsonrpc"u8, "2.0"u8);
        writer.WritePropertyName("id"u8);
        if (id.ValueKind == JsonValueKind.Undefined)
        {
            writer.WriteNullValue();
        }
        else
        {
            id.WriteTo(writer);
        }
        if (error is { } rpc)
        {
            response.StatusCode = rpc.Status;
            WriteError(writer, rpc.Code, rpc.Message);
        }
        else
        {
            writer.WritePropertyName("result"u8);
            WriteTool(writer, value!, isError);
        }
        writer.WriteEndObject();
        writer.Flush();
        response.ContentLength = writer.BytesCommitted;
    }

    private static void WriteCached(HttpResponse response, ReadOnlySpan<byte> id, ReadOnlySpan<byte> json)
    {
        var prefix = "{\"jsonrpc\":\"2.0\",\"id\":"u8;
        var separator = ",\"result\":"u8;
        var output = response.BodyWriter;
        var span = output.GetSpan(prefix.Length + id.Length + separator.Length + json.Length + 1);
        prefix.CopyTo(span);
        id.CopyTo(span[prefix.Length..]);
        var position = prefix.Length + id.Length;
        separator.CopyTo(span[position..]);
        position += separator.Length;
        json.CopyTo(span[position..]);
        position += json.Length;
        span[position++] = (byte)'}';
        response.ContentLength = position;
        output.Advance(position);
    }

    private static void WriteError(Utf8JsonWriter writer, int code, string message)
    {
        writer.WriteStartObject("error"u8);
        writer.WriteNumber("code"u8, code);
        writer.WriteString("message"u8, message);
        writer.WriteEndObject();
    }

    internal static void WriteTool(Utf8JsonWriter writer, object value, bool isError)
    {
        using var buffer = DirectJson.RentAsyncBuffer();
        using (var data = new Utf8JsonWriter(buffer, Options))
        {
            if (value is McpResponse result)
            {
                result.WriteTo(data);
            }
            else
            {
                JsonSerializer.Serialize(data, value, ServerJson.Options);
            }
        }
        writer.WriteStartObject();
        writer.WriteStartArray("content"u8);
        writer.WriteStartObject();
        writer.WriteString("type"u8, "text"u8);
        writer.WriteString("text"u8, buffer.WrittenSpan);
        writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WritePropertyName("structuredContent"u8);
        writer.WriteRawValue(buffer.WrittenSpan, skipInputValidation: true);
        writer.WriteBoolean("isError"u8, isError);
        writer.WriteEndObject();
    }
}
