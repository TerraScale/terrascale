using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Queues;

public static class AppQueueFormat
{
    public const string Ready = "ready";
    public const string ReasonMaxAttempts = "max_attempts";
    public const string ReasonRejected = "rejected";
    public const string ReasonMissingTenant = "missing_tenant";
    public const string ReasonTenantNotFound = "tenant_not_found";
    public const string ReasonTenantForbidden = "tenant_forbidden";

    public const int MaxNameLength = 96;
    public const int MaxKeyLength = 512;
    public const int MaxErrorLength = 2048;
    public const int DefaultMaxAttempts = 5;
    public const int DefaultLeaseSeconds = 30;
    public const int MaxLeaseSeconds = 3_600;
    public const int MaxReceiveBatch = 100;
    public const int MaxDelaySeconds = 604_800;
    public const int MaxJobDelaySeconds = 2_592_000;

    private static readonly SearchValues<char> NameChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-.:");

    public static bool IsValidQueueName(string? name) =>
        AppManifestReader.IsQueueName(name);

    public static bool IsValidCronName(string? name) =>
        name is { Length: >= 1 and <= 128 } && name.AsSpan().IndexOfAnyExcept(NameChars) < 0;

    public static bool IsValidTenant(string? tenant) =>
        tenant is { Length: <= 128 } && tenant.AsSpan().IndexOfAnyExcept(NameChars) < 0;

    public static bool IsValidKey(string? key) =>
        key is { Length: >= 1 and <= MaxKeyLength } && !key.AsSpan().ContainsAny('\n', '\0');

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
public sealed record AppQueueDuplicate(string Id, string Key, string? State, int Attempts);
public sealed record AppQueueBatch(IReadOnlyList<AppQueueMessage> Messages, DateTimeOffset? NextDueAt = null);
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
