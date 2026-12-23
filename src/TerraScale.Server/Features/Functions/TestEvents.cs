using System.Text;
using System.Text.Json;
using TerraScale.Functions.Runtime;

namespace TerraScale.Server.Features.Functions;

public static class TestEvents
{
    public static FunctionResult<FunctionEvent> For(HandlerRecord handler, JsonElement value, string? caller, string invocationId, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var json = value.ValueKind == JsonValueKind.Undefined ? "null"u8.ToArray() : JsonSerializer.SerializeToUtf8Bytes(value);
        return handler.Trigger switch
        {
            "call" => (FunctionEvent)new CallEvent(json, caller),
            "http" => Http(value, caller),
            "schedule" => (FunctionEvent)new ScheduleEvent(Text(value, "schedule") ?? "test", Time(value, "scheduledAt") ?? now, "test-" + invocationId),
            "change" => Change(value, invocationId, now),
            "queue" => (FunctionEvent)new QueueEvent(Text(value, "queue") ?? "test", "test-" + invocationId, Raw(value, "payload"), Int(value, "attempt") ?? 1, now),
            "job" => (FunctionEvent)new JobEvent("test-" + invocationId, Raw(value, "args")),
            _ => FunctionProblem.Invalid($"The handler {handler.Name} has the trigger {handler.Trigger}, which cannot be tested here."),
        };
    }

    private static FunctionResult<FunctionEvent> Http(JsonElement value, string? caller)
    {
        if (value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined or JsonValueKind.Null))
        {
            return FunctionProblem.Invalid("A test event for an http handler is { method, path, query, headers, body }.");
        }

        var body = value.ValueKind == JsonValueKind.Object && value.TryGetProperty("body", out var raw)
            ? raw.ValueKind == JsonValueKind.String ? Encoding.UTF8.GetBytes(raw.GetString() ?? string.Empty) : JsonSerializer.SerializeToUtf8Bytes(raw)
            : [];
        return (FunctionEvent)new HttpEvent(
            (Text(value, "method") ?? "GET").ToUpperInvariant(),
            Text(value, "path") is { Length: > 0 } path && path[0] == '/' ? path : "/",
            Pairs(value, "query"),
            Pairs(value, "headers"),
            body,
            caller);
    }

    private static FunctionResult<FunctionEvent> Change(JsonElement value, string invocationId, DateTimeOffset now)
    {
        if (Text(value, "database") is not { } database || Text(value, "collection") is not { } collection)
        {
            return FunctionProblem.Invalid("A test event for a change handler is { database, collection, changes: [{ op, id, before?, after? }] }.");
        }

        var changes = new List<ChangeRecord>();
        if (value.TryGetProperty("changes", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var change in list.EnumerateArray())
            {
                changes.Add(new ChangeRecord(
                    Text(change, "op") ?? "update",
                    Text(change, "id") ?? "test",
                    now.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                    change.TryGetProperty("before", out var before) ? JsonSerializer.SerializeToUtf8Bytes(before) : null,
                    change.TryGetProperty("after", out var after) ? JsonSerializer.SerializeToUtf8Bytes(after) : null,
                    now));
            }
        }

        return (FunctionEvent)new ChangeEvent(database, collection, null, "test-" + invocationId, changes);
    }

    private static string? Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var found) && found.ValueKind == JsonValueKind.String ? found.GetString() : null;

    private static int? Int(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var found) && found.TryGetInt32(out var number) ? number : null;

    private static DateTimeOffset? Time(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var found) && found.TryGetDateTimeOffset(out var at) ? at : null;

    private static byte[] Raw(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var found) ? JsonSerializer.SerializeToUtf8Bytes(found) : "null"u8.ToArray();

    private static List<KeyValuePair<string, string>> Pairs(JsonElement value, string name)
    {
        var pairs = new List<KeyValuePair<string, string>>();
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var found) && found.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in found.EnumerateObject())
            {
                pairs.Add(new(property.Name, property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() ?? string.Empty : property.Value.GetRawText()));
            }
        }

        return pairs;
    }
}
