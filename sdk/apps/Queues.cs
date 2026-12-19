using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TerraScale.Apps;

public sealed record EnqueueOptions
{
    public string Collection { get; init; } = Queues.DefaultCollection;

    public string Tenant { get; init; } = "";

    public string? IdempotencyKey { get; init; }

    public TimeSpan Delay { get; init; } = TimeSpan.Zero;

    public int MaxAttempts { get; init; } = Queues.DefaultMaxAttempts;
}

public sealed class QueueMessage
{
    internal QueueMessage(string collection, string id, string tenant, string queue, string? key,
        int maxAttempts, long enqueuedAtMs, long visibleAtMs, string json)
    {
        Collection = collection;
        Id = id;
        Tenant = tenant;
        Queue = queue;
        Key = key;
        MaxAttempts = maxAttempts;
        EnqueuedAtMs = enqueuedAtMs;
        VisibleAtMs = visibleAtMs;
        Json = json;
    }

    public string Collection { get; }
    public string Id { get; }
    public string Tenant { get; }
    public string Queue { get; }
    public string? Key { get; }
    public int MaxAttempts { get; }
    public long EnqueuedAtMs { get; }
    public long VisibleAtMs { get; }
    public string Json { get; }

    public bool ExistsIn(Request request)
    {
        foreach (var set in request.Results ?? [])
        {
            if (set.Collection != Collection)
            {
                continue;
            }
            foreach (var row in set.Rows)
            {
                if (row.Id == Id)
                {
                    return true;
                }
            }
        }
        return false;
    }
}

public sealed record QueueRejected(string Field, string Message);

public readonly union QueueMessageResult(QueueMessage, QueueRejected);

public static partial class Queues
{
    public const int Version = 1;
    public const string DefaultCollection = "queue_messages";
    public const int DefaultMaxAttempts = 5;
    public const int MaxNameLength = 128;
    public const int MaxKeyLength = 512;
    public const long MaxTimestampMs = 9_007_199_254_740_991;

    private const int MaxCollectionLength = 63;

    private const int MaxRecordBytes = 56 * 1024;

    private static readonly SearchValues<char> NameChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-.:");

    private static readonly SearchValues<char> CollectionTail =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789_");

    public static bool IsValidQueueName(string? name) =>
        name is { Length: >= 1 and <= MaxNameLength } && name.AsSpan().IndexOfAnyExcept(NameChars) < 0;

    public static bool IsValidTenant(string? tenant) =>
        tenant is { Length: <= MaxNameLength } && tenant.AsSpan().IndexOfAnyExcept(NameChars) < 0;

    public static bool IsValidKey(string? key) =>
        key is { Length: >= 1 and <= MaxKeyLength } && !key.AsSpan().ContainsAny('\n', '\0');

    public static bool IsValidCollection(string? name) =>
        name is { Length: >= 1 and <= MaxCollectionLength } && name[0] is >= 'a' and <= 'z'
        && name.AsSpan(1).IndexOfAnyExcept(CollectionTail) < 0;

    public static string DocumentIdFor(string tenant, string queue, string key)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes($"{tenant}\n{queue}\n{key}"), hash);
        return string.Concat("q", Convert.ToHexStringLower(hash[..20]));
    }

    public static QueueMessageResult Prepare(Request request, string queue, string payloadJson, EnqueueOptions? options = null)
    {
        options ??= new EnqueueOptions();
        if (request.Method != "POST")
        {
            return new QueueRejected("method", "Enqueue messages from a POST request.");
        }
        if (!request.HasDatabase)
        {
            return new QueueRejected("database", "Connect a database to the app before enqueuing messages.");
        }
        if (!IsValidCollection(options.Collection))
        {
            return new QueueRejected("collection", "Use a collection name of 1 to 63 lowercase letters, digits or '_', starting with a letter.");
        }
        if (!IsValidQueueName(queue))
        {
            return new QueueRejected("queue", $"Use a queue name of 1 to {MaxNameLength} letters, digits, '_', '-', '.' or ':'.");
        }
        if (!IsValidTenant(options.Tenant))
        {
            return new QueueRejected("tenant", $"Use a tenant of at most {MaxNameLength} letters, digits, '_', '-', '.' or ':'.");
        }
        if (options.IdempotencyKey is { } candidate && !IsValidKey(candidate))
        {
            return new QueueRejected("idempotencyKey", $"Use an idempotency key of 1 to {MaxKeyLength} characters without newlines.");
        }
        if (options.MaxAttempts < 1)
        {
            return new QueueRejected("maxAttempts", "Allow at least one delivery attempt.");
        }
        if (options.Delay < TimeSpan.Zero)
        {
            return new QueueRejected("delay", "Use a delay of zero or more.");
        }
        if (request.UnixTimeMs is <= 0 or > MaxTimestampMs)
        {
            return new QueueRejected("time", "The request has no valid timestamp.");
        }
        var now = request.UnixTimeMs;
        if (After(now, options.Delay) is not { } visibleAt)
        {
            return new QueueRejected("delay", "Use a shorter delay.");
        }
        if (payloadJson is null)
        {
            return new QueueRejected("payload", "Use a valid JSON payload.");
        }
        JsonElement payload;
        try
        {
            using var parsed = JsonDocument.Parse(payloadJson);
            payload = parsed.RootElement.Clone();
        }
        catch (JsonException)
        {
            return new QueueRejected("payload", "Use a valid JSON payload.");
        }
        var key = options.IdempotencyKey;
        var id = key is null ? RandomId() : DocumentIdFor(options.Tenant, queue, key);
        var json = Record(options.Tenant, queue, key, payload, options.MaxAttempts, now, visibleAt);
        if (Encoding.UTF8.GetByteCount(json) > MaxRecordBytes)
        {
            return new QueueRejected("payload", $"Keep the queued message within {MaxRecordBytes} bytes.");
        }
        return new QueueMessage(options.Collection, id, options.Tenant, queue, key, options.MaxAttempts, now, visibleAt, json);
    }

    private static string RandomId()
    {
        Span<byte> bytes = stackalloc byte[20];
        RandomNumberGenerator.Fill(bytes);
        return string.Concat("q", Convert.ToHexStringLower(bytes));
    }

    private static string Record(string tenant, string queue, string? key, JsonElement payload, int maxAttempts, long now, long visibleAt)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("format", Version);
            writer.WriteString("tenant", tenant);
            writer.WriteString("queue", queue);
            writer.WriteString("key", key);
            writer.WriteString("state", "ready");
            writer.WritePropertyName("payload");
            payload.WriteTo(writer);
            writer.WriteNumber("attempts", 0);
            writer.WriteNumber("max_attempts", maxAttempts);
            writer.WriteNumber("enqueued_at", now);
            writer.WriteNumber("visible_at", visibleAt);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}

public sealed partial class Response
{
    private HashSet<(string Collection, string Id)>? _queued;

    public static Response FindQueued(QueueMessage message) => Find(message.Collection, message.Id);

    public Response Enqueue(QueueMessage message)
    {
        Claim(message.Collection, message.Id);
        return Insert(message.Collection, message.Id, message.Json);
    }

    public Response Commit(QueueChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        foreach (var write in change.Writes)
        {
            Claim(write.Collection, write.Id);
        }
        foreach (var write in change.Writes)
        {
            if (write.Json is null)
            {
                Delete(write.Collection, write.Id, write.Expected);
            }
            else if (write.Op == "replace")
            {
                Replace(write.Collection, write.Id, write.Expected, write.Json);
            }
            else
            {
                Update(write.Collection, write.Id, write.Expected, write.Json);
            }
        }
        return this;
    }

    private void Claim(string collection, string id)
    {
        _queued ??= [];
        if (!_queued.Add((collection, id)))
        {
            throw new InvalidOperationException("Change each queue message at most once per response.");
        }
    }
}
