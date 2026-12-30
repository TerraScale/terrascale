using System.Text.Json.Serialization;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Management;

public sealed record DeletedHostedAppResponse(
    string Id,
    string Name,
    int BlobsDeleted,
    int SecretsDeleted,
    int JobsDeleted,
    int TicksDeleted,
    int RoomsClosed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, int>? CleanupCounts = null);

public sealed record AppRouteStatusItem(
    string Host,
    string Path,
    string Tenant,
    IReadOnlyList<string> Reserved,
    string State,
    string Source,
    string? Reason,
    string? ConflictApp,
    DateTimeOffset? VerifiedAt);

public sealed record AppRoutesResponse(
    string Version,
    string GeneratedUrl,
    IReadOnlyList<AppRouteStatusItem> Routes);

public static class AppRouteStates
{
    public const string Active = "active";
    public const string WaitingVerification = "waiting_verification";
    public const string Overridden = "overridden";
}

public static class AppRouteSources
{
    public const string Manifest = "manifest";
    public const string Domain = "domain";
    public const string Operator = "operator";
}

public sealed record AppCronLastRun(
    string Id,
    DateTimeOffset SlotAt,
    string State,
    int Attempts,
    DateTimeOffset? FinishedAt,
    string? LastError);

public sealed record AppCronTriggerItem(
    string Name,
    string Schedule,
    string Timezone,
    string Export,
    AppCronLastRun? LastRun,
    DateTimeOffset? NextRunAt);

public sealed record AppQueueTriggerItem(
    string Name,
    string Database,
    string Export,
    int MaxAttempts,
    int Concurrency,
    bool DatabaseAvailable,
    long Waiting,
    long Running,
    long Dead);

public sealed record AppTriggersResponse(
    string Version,
    IReadOnlyList<AppCronTriggerItem> Crons,
    IReadOnlyList<AppQueueTriggerItem> Queues);

public sealed record RunAppCronRequest(DateTimeOffset? ScheduledAt = null, string? TenantId = null);

public sealed record RunAppCronResponse(
    string Name,
    string Export,
    string TickId,
    DateTimeOffset ScheduledAt,
    int Status,
    int DurationMs,
    string Version,
    string? ErrorCode,
    int Ran = 1,
    int Failed = 0);

public sealed record RetryAppQueueMessageResponse(
    string Queue,
    string Id,
    string State,
    int Attempts,
    int MaxAttempts,
    DateTimeOffset VisibleAt);

public sealed record AppDeadMessageItem(
    string Id,
    int Attempts,
    int MaxAttempts,
    DateTimeOffset? FailedAt,
    string? Reason,
    string? LastError,
    string? TenantId,
    int SizeBytes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Payload = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PayloadTruncated = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PayloadUntrusted = null);

public sealed record AppDeadMessageListResponse(
    string Queue,
    IReadOnlyList<AppDeadMessageItem> Items,
    string? NextCursor);

public sealed record AppDeadMessageBatchRequest(IReadOnlyList<string> Ids);

public sealed record AppDeadMessageSkipped(string Id, string Reason);

public sealed record RetryAppDeadMessagesResponse(
    string Queue,
    IReadOnlyList<string> Retried,
    IReadOnlyList<AppDeadMessageSkipped> Skipped);

public sealed record DeleteAppDeadMessagesResponse(
    string Queue,
    IReadOnlyList<string> Deleted,
    IReadOnlyList<AppDeadMessageSkipped> Skipped);

public sealed record AppJobSummary(
    string Id,
    string Export,
    string State,
    int Attempts,
    int MaxAttempts,
    DateTimeOffset DueAt,
    DateTimeOffset? LeaseUntil,
    string? Dedupe,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? FinishedAt);

public sealed record AppJobListResponse(
    IReadOnlyList<AppJobSummary> Items,
    string? NextCursor);

public sealed record CancelAppJobResponse(
    string Id,
    string State,
    bool AlreadyCancelled);

public sealed record AppAssetListResponse(
    string Version,
    int Total,
    IReadOnlyList<AppAssetEntry> Items,
    string? NextCursor);

public sealed record AppLogItemView(
    string Kind,
    string Node,
    long Sequence,
    DateTimeOffset At,
    string Version,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Method = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Path = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Status = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? DurationMs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Trigger = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ErrorCode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Level = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, string>? Fields = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InvocationId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TenantId = null);

public sealed record AppUnavailableServer(string Node, string Region, string Reason);

public sealed record AppLogsResponse(
    IReadOnlyList<AppLogItemView> Items,
    string? NextCursor,
    bool HasMore,
    bool Gap,
    long Missed,
    IReadOnlyList<string> Servers,
    IReadOnlyList<AppUnavailableServer> UnavailableServers);

public sealed record AppPeerLogsResponse(
    string Node,
    string Region,
    IReadOnlyList<AppLogItemView> Items,
    string? NextCursor,
    bool HasMore,
    int Retained,
    long RetainedBytes,
    long Missed,
    bool Gap);

public sealed record AppLogServersEvent(
    IReadOnlyList<string> Servers,
    IReadOnlyList<AppUnavailableServer> UnavailableServers);

public sealed record AppLogGapEvent(string Node, long Missed);

public sealed record InvokeHostedAppRequest(
    string Path,
    string? Method = null,
    string? Query = null,
    IReadOnlyList<string[]>? Headers = null,
    string? Body = null,
    string? BodyEncoding = null,
    string? ExpectedVersion = null,
    string? Export = null);

public sealed record InvokeHostedAppResponse(
    int Status,
    IReadOnlyList<string[]> Headers,
    string Body,
    string BodyEncoding,
    string Version,
    int DurationMs);

public sealed record AppBlobSweepResult(int AppsChecked, int BlobsDeleted, int Failed);
