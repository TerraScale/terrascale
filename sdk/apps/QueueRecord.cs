using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TerraScale.Apps;

internal static class QueueFields
{
    public const string Format = "format";
    public const string Tenant = "tenant";
    public const string Queue = "queue";
    public const string Key = "key";
    public const string State = "state";
    public const string Payload = "payload";
    public const string Attempts = "attempts";
    public const string MaxAttempts = "max_attempts";
    public const string EnqueuedAt = "enqueued_at";
    public const string VisibleAt = "visible_at";
    public const string LeaseOwner = "lease_owner";
    public const string LeaseId = "lease_id";
    public const string LastError = "last_error";
    public const string DeadReason = "dead_reason";
    public const string FinishedAt = "finished_at";

    public const string Ready = "ready";
    public const string Leased = "leased";
    public const string Done = "done";
    public const string Dead = "dead";

    public const string ReasonMaxAttempts = "max_attempts";
    public const string ReasonRejected = "rejected";

    public const int MaxErrorLength = 2048;

    public static string Truncate(string error) => error.Length <= MaxErrorLength ? error : error[..MaxErrorLength];
}

internal readonly record struct QueueWrite(string Op, string Collection, string Id, string Expected, string? Json);

internal readonly record struct QueueRecord(
    Document Document,
    string Tenant,
    string Queue,
    string? Key,
    string State,
    int Attempts,
    int MaxAttempts,
    long EnqueuedAtMs,
    long VisibleAtMs,
    string? LeaseId,
    string? LastError)
{
    public string Id => Document.Id;

    public string Version => Document.UpdatedAt;

    public JsonElement Payload =>
        Document.Data.TryGetProperty(QueueFields.Payload, out var payload) ? payload.Clone() : default;

    public static bool TryRead(Document document, out QueueRecord record)
    {
        var data = document.Data;
        if (data.ValueKind != JsonValueKind.Object
            || !TryInt(data, QueueFields.Format, out var format) || format != Queues.Version
            || !TryString(data, QueueFields.Tenant, out var tenant)
            || !TryString(data, QueueFields.Queue, out var queue)
            || !TryString(data, QueueFields.State, out var state)
            || !TryInt(data, QueueFields.Attempts, out var attempts)
            || !TryInt(data, QueueFields.MaxAttempts, out var maxAttempts)
            || !TryLong(data, QueueFields.EnqueuedAt, out var enqueuedAt)
            || !TryLong(data, QueueFields.VisibleAt, out var visibleAt))
        {
            record = default;
            return false;
        }
        record = new QueueRecord(document, tenant, queue, Optional(data, QueueFields.Key), state, attempts, maxAttempts,
            enqueuedAt, visibleAt, Optional(data, QueueFields.LeaseId), Optional(data, QueueFields.LastError));
        return true;
    }

    public QueueWrite Patch(string collection, params (string Name, DocumentValue Value)[] set) =>
        new("update", collection, Id, Version, Write(writer =>
        {
            foreach (var (name, value) in set)
            {
                writer.WritePropertyName(name);
                value.WriteTo(writer);
            }
        }));

    public QueueWrite Rewrite(string collection, string[] unset, params (string Name, DocumentValue Value)[] set) =>
        new("replace", collection, Id, Version, Rewritten(Document.Data, unset, set));

    private static string Rewritten(JsonElement data, string[] unset, (string Name, DocumentValue Value)[] set) =>
        Write(writer =>
        {
            foreach (var property in data.EnumerateObject())
            {
                if (unset.Contains(property.Name, StringComparer.Ordinal) || Array.Exists(set, x => x.Name == property.Name))
                {
                    continue;
                }
                property.WriteTo(writer);
            }
            foreach (var (name, value) in set)
            {
                writer.WritePropertyName(name);
                value.WriteTo(writer);
            }
        });

    public QueueWrite Delete(string collection) => new("delete", collection, Id, Version, null);

    public static string NewLeaseId()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexStringLower(bytes);
    }

    private static string Write(Action<Utf8JsonWriter> body)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static bool TryString(JsonElement data, string name, out string value)
    {
        if (data.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String)
        {
            value = element.GetString()!;
            return true;
        }
        value = "";
        return false;
    }

    private static string? Optional(JsonElement data, string name) => TryString(data, name, out var value) ? value : null;

    private static bool TryInt(JsonElement data, string name, out int value)
    {
        if (data.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value))
        {
            return true;
        }
        value = 0;
        return false;
    }

    private static bool TryLong(JsonElement data, string name, out long value)
    {
        if (data.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out value))
        {
            return true;
        }
        value = 0;
        return false;
    }
}
