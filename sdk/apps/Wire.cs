using System.Buffers;
using System.Text;
using System.Text.Json;

namespace TerraScale.Apps;

public static partial class ApplicationExports
{
    public static partial string Handle(string request)
    {
        using var document = JsonDocument.Parse(request);
        var input = new Request(document.RootElement);
        var response = global::App.Handle(input);
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteNumber("status", response.Status);
        if (response.Read is { } query)
        {
            query(writer);
        }
        else if (response.Partition is { } partition)
        {
            writer.WriteString("partition", partition);
        }
        else if (response.Body is { } body)
        {
            writer.WriteString("body", body);
            WriteOptional(writer, "format", response.Format);
            WriteOptional(writer, "filename", response.Filename);
        }
        else
        {
            writer.WriteStartObject("page");
            writer.WriteString("title", response.Title);
            WriteOptional(writer, "description", response.Description);
            WriteOptional(writer, "brand", response.Brand);
            WriteOptional(writer, "accent", response.Accent);
            WriteOptional(writer, "language", response.Language);
            writer.WriteBoolean("live", response.Live);
            WriteChildren(writer, response.Children ?? []);
            writer.WriteEndObject();
        }

        if (response.Status < 400 && response.Partition is null && response.Read is null)
        {
            response.Storage?.Invoke(writer);
            response.Write?.Invoke(writer);
            input.WriteState(writer);
        }

        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteChildren(Utf8JsonWriter writer, Node[] children)
    {
        writer.WriteStartArray("children");
        foreach (var node in children)
        {
            if (node.Kind == "text" && string.IsNullOrWhiteSpace(node.Text))
            {
                continue;
            }

            writer.WriteStartObject();
            writer.WriteString("kind", node.Kind);
            WriteOptional(writer, "text", node.Text);
            WriteOptional(writer, "value", node.Value);
            WriteOptional(writer, "name", node.Name);
            WriteOptional(writer, "action", node.Action);
            WriteOptional(writer, "tone", node.Tone);
            if (node.Children is { Length: > 0 } nested)
            {
                WriteChildren(writer, nested);
            }
            if (node.Disabled)
            {
                writer.WriteBoolean("disabled", true);
            }
            if (node.Required)
            {
                writer.WriteBoolean("required", true);
            }
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(name, value);
        }
    }
}
