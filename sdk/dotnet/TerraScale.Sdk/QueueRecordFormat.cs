using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScale.Sdk;

public static class QueueRecordFormat
{
    public const int Version = 1;

    public const string DefaultCollection = "queue_messages";

    public const string ScanIndex = "queue_scan";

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
    public const string ReasonInvalidPayload = "invalid_payload";

    public const int MaxNameLength = 128;

    public const int MaxKeyLength = 512;

    public const int MaxErrorLength = 2048;

    private static readonly SearchValues<char> NameChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-.:");

    public static IReadOnlyList<string> ScanIndexFields { get; } = [Tenant, Queue, State, VisibleAt];

    public static bool IsValidQueueName(string? name) =>
        name is { Length: >= 1 and <= MaxNameLength } && name.AsSpan().IndexOfAnyExcept(NameChars) < 0;

    public static bool IsValidTenant(string? tenant) =>
        tenant is { Length: <= MaxNameLength } && tenant.AsSpan().IndexOfAnyExcept(NameChars) < 0;

    public static bool IsValidKey(string? key) =>
        key is { Length: >= 1 and <= MaxKeyLength } && !key.AsSpan().ContainsAny('\n', '\0');

    public static string DocumentIdFor(string tenant, string queue, string key)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(key);
        var text = $"{tenant}\n{queue}\n{key}";
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(text), hash);
        return string.Concat("q", Convert.ToHexStringLower(hash[..20]));
    }

    public static string Truncate(string? error) =>
        error is null ? string.Empty : error.Length <= MaxErrorLength ? error : error[..MaxErrorLength];

    internal static JsonObject NewRecord(
        string? id,
        string tenant,
        string queue,
        string? key,
        JsonNode? payload,
        int maxAttempts,
        long nowMs,
        long visibleAtMs)
    {
        var record = new JsonObject();
        if (id is not null)
        {
            record["id"] = id;
        }
        record[Format] = Version;
        record[Tenant] = tenant;
        record[Queue] = queue;
        record[Key] = key;
        record[State] = Ready;
        record[Payload] = payload;
        record[Attempts] = 0;
        record[MaxAttempts] = maxAttempts;
        record[EnqueuedAt] = nowMs;
        record[VisibleAt] = visibleAtMs;
        return record;
    }
}

public readonly record struct QueueRecord(
    string Id,
    DateTimeOffset Version,
    int Format,
    string Tenant,
    string Queue,
    string? Key,
    string State,
    JsonElement Payload,
    int Attempts,
    int MaxAttempts,
    long EnqueuedAtMs,
    long VisibleAtMs,
    string? LeaseOwner,
    string? LeaseId,
    string? LastError,
    string? DeadReason,
    long? FinishedAtMs)
{
    public static bool TryRead(StoredDocument document, out QueueRecord record)
    {
        ArgumentNullException.ThrowIfNull(document);
        var data = document.Data;
        if (!TryInt(data, QueueRecordFormat.Format, out var format)
            || format != QueueRecordFormat.Version
            || !TryString(data, QueueRecordFormat.Tenant, out var tenant)
            || !TryString(data, QueueRecordFormat.Queue, out var queue)
            || !TryString(data, QueueRecordFormat.State, out var state)
            || !TryInt(data, QueueRecordFormat.Attempts, out var attempts)
            || !TryInt(data, QueueRecordFormat.MaxAttempts, out var maxAttempts)
            || !TryLong(data, QueueRecordFormat.EnqueuedAt, out var enqueuedAt)
            || !TryLong(data, QueueRecordFormat.VisibleAt, out var visibleAt))
        {
            record = default;
            return false;
        }
        record = new QueueRecord(
            document.Id,
            document.UpdatedAt,
            format,
            tenant,
            queue,
            OptionalString(data, QueueRecordFormat.Key),
            state,
            data.TryGetValue(QueueRecordFormat.Payload, out var payload) ? payload : default,
            attempts,
            maxAttempts,
            enqueuedAt,
            visibleAt,
            OptionalString(data, QueueRecordFormat.LeaseOwner),
            OptionalString(data, QueueRecordFormat.LeaseId),
            OptionalString(data, QueueRecordFormat.LastError),
            OptionalString(data, QueueRecordFormat.DeadReason),
            TryLong(data, QueueRecordFormat.FinishedAt, out var finished) ? finished : null);
        return true;
    }

    private static bool TryString(IReadOnlyDictionary<string, JsonElement> data, string name, out string value)
    {
        if (data.TryGetValue(name, out var element) && element.ValueKind == JsonValueKind.String)
        {
            value = element.GetString()!;
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static string? OptionalString(IReadOnlyDictionary<string, JsonElement> data, string name) =>
        TryString(data, name, out var value) ? value : null;

    private static bool TryInt(IReadOnlyDictionary<string, JsonElement> data, string name, out int value)
    {
        if (data.TryGetValue(name, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value))
        {
            return true;
        }
        value = 0;
        return false;
    }

    private static bool TryLong(IReadOnlyDictionary<string, JsonElement> data, string name, out long value)
    {
        if (data.TryGetValue(name, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out value))
        {
            return true;
        }
        value = 0;
        return false;
    }
}
