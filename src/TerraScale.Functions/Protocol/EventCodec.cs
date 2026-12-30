using System.Text;
using System.Text.Json;
using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Protocol;

public readonly union EventRead(FunctionEvent, FrameViolation);

public static class EventCodec
{
    public static JsonElement Encode(FunctionEvent value)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Write(writer, value);
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    public static EventRead Decode(JsonElement element)
    {
        try
        {
            return Read(element, 0);
        }
        catch (InvalidOperationException error)
        {
            return new FrameViolation("event is not valid: " + error.Message);
        }
        catch (FormatException error)
        {
            return new FrameViolation("event is not valid: " + error.Message);
        }
        catch (KeyNotFoundException error)
        {
            return new FrameViolation("event is not valid: " + error.Message);
        }
    }

    private static void Write(Utf8JsonWriter writer, FunctionEvent value)
    {
        writer.WriteStartObject();
        switch (value)
        {
            case HttpEvent http:
                writer.WriteString("kind", "http");
                writer.WriteString("method", http.Method);
                writer.WriteString("path", http.Path);
                Pairs(writer, "query", http.Query);
                Pairs(writer, "headers", http.Headers);
                writer.WriteBase64String("body", http.Body.Span);
                Optional(writer, "caller", http.Caller);
                break;
            case CallEvent call:
                writer.WriteString("kind", "call");
                Raw(writer, "args", call.ArgsJson);
                Optional(writer, "caller", call.Caller);
                break;
            case ScheduleEvent schedule:
                writer.WriteString("kind", "schedule");
                writer.WriteString("schedule", schedule.Schedule);
                writer.WriteString("scheduledAt", schedule.ScheduledAt);
                writer.WriteString("fireId", schedule.FireId);
                break;
            case ChangeEvent change:
                writer.WriteString("kind", "change");
                writer.WriteString("database", change.Database);
                writer.WriteString("collection", change.Collection);
                Optional(writer, "tenant", change.Tenant);
                writer.WriteString("deliveryId", change.DeliveryId);
                writer.WriteStartArray("changes");
                foreach (var record in change.Changes)
                {
                    writer.WriteStartObject();
                    writer.WriteString("op", record.Op);
                    writer.WriteString("id", record.Id);
                    writer.WriteString("version", record.Version);
                    Raw(writer, "before", record.BeforeJson);
                    Raw(writer, "after", record.AfterJson);
                    writer.WriteString("committedAt", record.CommittedAt);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                break;
            case QueueEvent queue:
                writer.WriteString("kind", "queue");
                writer.WriteString("queue", queue.Queue);
                writer.WriteString("messageId", queue.MessageId);
                Raw(writer, "payload", queue.PayloadJson);
                writer.WriteNumber("attempt", queue.Attempt);
                writer.WriteString("enqueuedAt", queue.EnqueuedAt);
                if (queue.Messages is { Count: > 0 } messages)
                {
                    writer.WriteStartArray("messages");
                    foreach (var item in messages)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("messageId", item.MessageId);
                        Raw(writer, "payload", item.PayloadJson);
                        writer.WriteNumber("attempt", item.Attempt);
                        writer.WriteString("enqueuedAt", item.EnqueuedAt);
                        Optional(writer, "group", item.Group);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                }

                break;
            case JobEvent job:
                writer.WriteString("kind", "job");
                writer.WriteString("jobId", job.JobId);
                Raw(writer, "args", job.ArgsJson);
                break;
            case TestEvent test:
                writer.WriteString("kind", "test");
                writer.WriteBoolean("dryRunWrites", test.DryRunWrites);
                writer.WritePropertyName("inner");
                Write(writer, test.Inner);
                break;
        }

        writer.WriteEndObject();
    }

    private static EventRead Read(JsonElement element, int depth)
    {
        var kind = element.GetProperty("kind").GetString();
        return kind switch
        {
            "http" => (FunctionEvent)new HttpEvent(
                Text(element, "method"),
                Text(element, "path"),
                Pairs(element, "query"),
                Pairs(element, "headers"),
                element.GetProperty("body").GetBytesFromBase64(),
                OptionalText(element, "caller")),
            "call" => (FunctionEvent)new CallEvent(Raw(element, "args") ?? "null"u8.ToArray(), OptionalText(element, "caller")),
            "schedule" => (FunctionEvent)new ScheduleEvent(Text(element, "schedule"), element.GetProperty("scheduledAt").GetDateTimeOffset(), Text(element, "fireId")),
            "change" => (FunctionEvent)new ChangeEvent(
                Text(element, "database"),
                Text(element, "collection"),
                OptionalText(element, "tenant"),
                Text(element, "deliveryId"),
                [.. element.GetProperty("changes").EnumerateArray().Select(static record => new ChangeRecord(
                    Text(record, "op"),
                    Text(record, "id"),
                    Text(record, "version"),
                    Raw(record, "before"),
                    Raw(record, "after"),
                    record.GetProperty("committedAt").GetDateTimeOffset()))]),
            "queue" => (FunctionEvent)new QueueEvent(
                Text(element, "queue"),
                Text(element, "messageId"),
                Raw(element, "payload") ?? "null"u8.ToArray(),
                element.GetProperty("attempt").GetInt32(),
                element.GetProperty("enqueuedAt").GetDateTimeOffset(),
                element.TryGetProperty("messages", out var items) && items.ValueKind == JsonValueKind.Array
                    ? [.. items.EnumerateArray().Select(static item => new QueueBatchItem(
                        Text(item, "messageId"),
                        Raw(item, "payload") ?? "null"u8.ToArray(),
                        item.GetProperty("attempt").GetInt32(),
                        item.GetProperty("enqueuedAt").GetDateTimeOffset(),
                        OptionalText(item, "group")))]
                    : null),
            "job" => (FunctionEvent)new JobEvent(Text(element, "jobId"), Raw(element, "args") ?? "null"u8.ToArray()),
            "test" when depth == 0 => Read(element.GetProperty("inner"), 1) switch
            {
                FunctionEvent inner => (FunctionEvent)new TestEvent(inner, element.GetProperty("dryRunWrites").GetBoolean()),
                FrameViolation violation => violation,
            },
            _ => new FrameViolation($"event kind {kind} is not known"),
        };
    }

    private static string Text(JsonElement element, string name) =>
        element.GetProperty(name).GetString() ?? throw new FormatException(name + " is null");

    private static string? OptionalText(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static byte[]? Raw(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? Encoding.UTF8.GetBytes(value.GetRawText()) : null;

    private static List<KeyValuePair<string, string>> Pairs(JsonElement element, string name) =>
        [.. element.GetProperty(name).EnumerateArray().Select(static pair => new KeyValuePair<string, string>(pair[0].GetString() ?? string.Empty, pair[1].GetString() ?? string.Empty))];

    private static void Pairs(Utf8JsonWriter writer, string name, IReadOnlyList<KeyValuePair<string, string>> pairs)
    {
        writer.WriteStartArray(name);
        foreach (var pair in pairs)
        {
            writer.WriteStartArray();
            writer.WriteStringValue(pair.Key);
            writer.WriteStringValue(pair.Value);
            writer.WriteEndArray();
        }

        writer.WriteEndArray();
    }

    private static void Raw(Utf8JsonWriter writer, string name, ReadOnlyMemory<byte>? json)
    {
        if (json is { Length: > 0 } value)
        {
            writer.WritePropertyName(name);
            writer.WriteRawValue(value.Span);
        }
    }

    private static void Optional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(name, value);
        }
    }
}
