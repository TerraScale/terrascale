using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Queues;

public static class AppQueueFormat
{
    public const int Version = 1;
    public const string Collection = "queue_messages";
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
    public const string Traceparent = "traceparent";
    public const string UnsetKey = "$unset";

    public const string Ready = "ready";
    public const string Leased = "leased";
    public const string Done = "done";
    public const string Dead = "dead";

    public const string ReasonMaxAttempts = "max_attempts";
    public const string ReasonRejected = "rejected";
    public const string ReasonMissingTenant = "missing_tenant";
    public const string ReasonTenantNotFound = "tenant_not_found";
    public const string ReasonTenantForbidden = "tenant_forbidden";

    public const int MaxNameLength = 128;
    public const int MaxKeyLength = 512;
    public const int MaxErrorLength = 2048;
    public const int DefaultMaxAttempts = 5;
    public const int DefaultLeaseSeconds = 30;
    public const int MaxLeaseSeconds = 43_200;
    public const int MaxReceiveBatch = 100;
    public const int MaxDelaySeconds = 2_592_000;

    private static readonly SearchValues<char> NameChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-.:");

    public static IReadOnlyList<string> ScanIndexFields { get; } = [Tenant, Queue, State, VisibleAt];

    public static CreateCollectionRequest CollectionDefinition() =>
        new(Collection, CollectionMode.Schemaless, null, [new IndexDefinition(ScanIndex, ScanIndexFields)]);

    public static CreateIndexRequest ScanIndexRequest() =>
        new(ScanIndex, ScanIndexFields);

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
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes($"{tenant}\n{queue}\n{key}"), hash);
        return string.Concat("q", Convert.ToHexStringLower(hash[..20]));
    }

    public static string NewLeaseToken()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexStringLower(bytes);
    }

    public static string TruncateError(string? text) =>
        text is null ? string.Empty : text.Length <= MaxErrorLength ? text : text[..MaxErrorLength];

    public static long CeilMilliseconds(TimeSpan span) =>
        span.Ticks / TimeSpan.TicksPerMillisecond + (span.Ticks % TimeSpan.TicksPerMillisecond > 0 ? 1 : 0);
}

public sealed record AppQueueOptions
{
    public TimeSpan DefaultVisibilityTimeout { get; init; } = TimeSpan.FromSeconds(AppQueueFormat.DefaultLeaseSeconds);
    public int DefaultMaxAttempts { get; init; } = AppQueueFormat.DefaultMaxAttempts;
    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan RetryMaxDelay { get; init; } = TimeSpan.FromMinutes(5);
    public int ScanLimit { get; init; } = 32;
    public bool KeepCompletedKeys { get; init; } = true;
    public string ConsumerId { get; init; } = $"{Environment.MachineName}-{Environment.ProcessId}";
}

public readonly record struct AppQueueRecord(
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
    long? FinishedAtMs,
    string? Traceparent = null)
{
    public static bool TryRead(StoredDocument document, out AppQueueRecord record)
    {
        var data = document.Data;
        if (!TryInt(data, AppQueueFormat.Format, out var format)
            || format != AppQueueFormat.Version
            || !TryString(data, AppQueueFormat.Tenant, out var tenant)
            || !TryString(data, AppQueueFormat.Queue, out var queue)
            || !TryString(data, AppQueueFormat.State, out var state)
            || !TryInt(data, AppQueueFormat.Attempts, out var attempts)
            || !TryInt(data, AppQueueFormat.MaxAttempts, out var maxAttempts)
            || !TryLong(data, AppQueueFormat.EnqueuedAt, out var enqueuedAt)
            || !TryLong(data, AppQueueFormat.VisibleAt, out var visibleAt))
        {
            record = default;
            return false;
        }

        record = new AppQueueRecord(
            document.Id,
            document.UpdatedAt,
            format,
            tenant,
            queue,
            OptionalString(data, AppQueueFormat.Key),
            state,
            data.TryGetValue(AppQueueFormat.Payload, out var payload) ? payload.Clone() : default,
            attempts,
            maxAttempts,
            enqueuedAt,
            visibleAt,
            OptionalString(data, AppQueueFormat.LeaseOwner),
            OptionalString(data, AppQueueFormat.LeaseId),
            OptionalString(data, AppQueueFormat.LastError),
            OptionalString(data, AppQueueFormat.DeadReason),
            TryLong(data, AppQueueFormat.FinishedAt, out var finished) ? finished : null,
            OptionalString(data, AppQueueFormat.Traceparent));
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

public sealed record AppQueueMessage(
    string Id,
    string Tenant,
    string Queue,
    string? Key,
    JsonElement Payload,
    int Attempt,
    int MaxAttempts,
    DateTimeOffset EnqueuedAt,
    DateTimeOffset ExpiresAt,
    string Lease,
    DateTimeOffset Version,
    string? LastError,
    string? Traceparent = null);

public sealed record AppQueueEnqueued(string Id, string? Key, DateTimeOffset VisibleAt);
public sealed record AppQueueDuplicate(string Id, string Key, string State, int Attempts);
public sealed record AppQueueBatch(IReadOnlyList<AppQueueMessage> Messages);
public sealed record AppQueueAcked(string Id, bool Retained);
public sealed record AppQueueRetryScheduled(string Id, int Attempt, DateTimeOffset VisibleAt);
public sealed record AppQueueDeadLettered(string Id, string Reason, int Attempts);
public sealed record AppQueueExtended(string Id, string Lease, DateTimeOffset ExpiresAt, DateTimeOffset Version);
public sealed record AppQueueLeaseLost(string Id);

public readonly union AppQueueSendOutcome(AppQueueEnqueued, AppQueueDuplicate, HostFailure);
public readonly union AppQueueReceiveOutcome(AppQueueBatch, HostFailure);
public readonly union AppQueueAckOutcome(AppQueueAcked, AppQueueLeaseLost, HostFailure);
public readonly union AppQueueRetryOutcome(AppQueueRetryScheduled, AppQueueDeadLettered, AppQueueLeaseLost, HostFailure);
public readonly union AppQueueDeadLetterOutcome(AppQueueDeadLettered, AppQueueLeaseLost, HostFailure);
public readonly union AppQueueExtendOutcome(AppQueueExtended, AppQueueLeaseLost, HostFailure);
