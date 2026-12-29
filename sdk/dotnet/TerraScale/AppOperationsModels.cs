namespace TerraScale;

public sealed record AppRouteInfo(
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
    IReadOnlyList<AppRouteInfo> Routes);

public sealed record AppCronLastRun(
    string Id,
    DateTimeOffset SlotAt,
    string State,
    int Attempts,
    DateTimeOffset? FinishedAt,
    string? LastError);

public sealed record AppCronTriggerInfo(
    string Name,
    string Schedule,
    string Timezone,
    string Export,
    AppCronLastRun? LastRun,
    DateTimeOffset? NextRunAt);

public sealed record AppQueueTriggerInfo(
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
    IReadOnlyList<AppCronTriggerInfo> Crons,
    IReadOnlyList<AppQueueTriggerInfo> Queues);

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
    string? Payload = null,
    bool? PayloadTruncated = null,
    bool? PayloadUntrusted = null);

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

public sealed record AppJobListResponse(IReadOnlyList<AppJobSummary> Items, string? NextCursor);

public sealed record CancelAppJobResponse(string Id, string State, bool AlreadyCancelled);

public sealed record AppAssetListResponse(
    string Version,
    int Total,
    IReadOnlyList<AppAssetEntry> Items,
    string? NextCursor);

public sealed record PurgeCacheRequest(
    IReadOnlyList<string>? Tags = null,
    IReadOnlyList<string>? Paths = null);

public sealed record PurgeCacheResponse(
    int Purged,
    int Tags,
    int Paths,
    string Delivered);

public readonly union AppRoutesOutcome(AppRoutesResponse, ApiFailure) : ISdkOutcome<AppRoutesOutcome>
{
    static AppRoutesOutcome ISdkOutcome<AppRoutesOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppTriggersOutcome(AppTriggersResponse, ApiFailure) : ISdkOutcome<AppTriggersOutcome>
{
    static AppTriggersOutcome ISdkOutcome<AppTriggersOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RunAppCronOutcome(RunAppCronResponse, ApiFailure) : ISdkOutcome<RunAppCronOutcome>
{
    static RunAppCronOutcome ISdkOutcome<RunAppCronOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RetryAppQueueMessageOutcome(RetryAppQueueMessageResponse, ApiFailure) : ISdkOutcome<RetryAppQueueMessageOutcome>
{
    static RetryAppQueueMessageOutcome ISdkOutcome<RetryAppQueueMessageOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppDeadMessageListOutcome(AppDeadMessageListResponse, ApiFailure) : ISdkOutcome<AppDeadMessageListOutcome>
{
    static AppDeadMessageListOutcome ISdkOutcome<AppDeadMessageListOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RetryAppDeadMessagesOutcome(RetryAppDeadMessagesResponse, ApiFailure) : ISdkOutcome<RetryAppDeadMessagesOutcome>
{
    static RetryAppDeadMessagesOutcome ISdkOutcome<RetryAppDeadMessagesOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeleteAppDeadMessagesOutcome(DeleteAppDeadMessagesResponse, ApiFailure) : ISdkOutcome<DeleteAppDeadMessagesOutcome>
{
    static DeleteAppDeadMessagesOutcome ISdkOutcome<DeleteAppDeadMessagesOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppJobListOutcome(AppJobListResponse, ApiFailure) : ISdkOutcome<AppJobListOutcome>
{
    static AppJobListOutcome ISdkOutcome<AppJobListOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CancelAppJobOutcome(CancelAppJobResponse, ApiFailure) : ISdkOutcome<CancelAppJobOutcome>
{
    static CancelAppJobOutcome ISdkOutcome<CancelAppJobOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppAssetListOutcome(AppAssetListResponse, ApiFailure) : ISdkOutcome<AppAssetListOutcome>
{
    static AppAssetListOutcome ISdkOutcome<AppAssetListOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PurgeCacheOutcome(PurgeCacheResponse, ApiFailure) : ISdkOutcome<PurgeCacheOutcome>
{
    static PurgeCacheOutcome ISdkOutcome<PurgeCacheOutcome>.FromFailure(ApiFailure failure) => failure;
}
