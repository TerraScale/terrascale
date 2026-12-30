using System.Buffers;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Queues;

public static class AppJobStates
{
    public const string Scheduled = "scheduled";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static IReadOnlyList<string> All { get; } = [Scheduled, Running, Succeeded, Failed, Cancelled];
}

public sealed record AppJobOptions
{
    public int MaxPendingPerApp { get; init; } = 1000;
    public int DefaultMaxAttempts { get; init; } = 5;
    public TimeSpan DefaultLeaseDuration { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan RetryMaxDelay { get; init; } = TimeSpan.FromHours(1);
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromDays(30);
    public int MaxPayloadBytes { get; init; } = 512 * 1024;
    public int ScanLimit { get; init; } = 32;
}

public sealed record AppJobRecord(
    string Id,
    string ProjectId,
    string AppId,
    string Export,
    JsonElement Payload,
    DateTimeOffset DueAt,
    string State,
    int Attempts,
    int MaxAttempts,
    string? LeaseToken,
    DateTimeOffset? LeaseUntil,
    string? Dedupe,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? FinishedAt,
    string? TenantId = null,
    string? Traceparent = null);

public sealed record AppJobScheduled(string Id, DateTimeOffset DueAt);
public sealed record AppJobDuplicate(AppJobRecord Existing);
public sealed record AppJobLimitExceeded(string AppId, int Limit);
public sealed record AppJobNotFound(string Id);
public sealed record AppJobCancelled(string Id, bool AlreadyCancelled);
public sealed record AppJobNotCancellable(string Id, string State);
public sealed record AppJobClaimBatch(IReadOnlyList<AppJobRecord> Jobs);
public sealed record AppJobCompleted(string Id);
public sealed record AppJobRetryScheduled(string Id, int Attempts, DateTimeOffset DueAt);
public sealed record AppJobFailed(string Id, int Attempts, string? LastError);
public sealed record AppJobExtended(string Id, string LeaseToken, DateTimeOffset LeaseUntil);
public sealed record AppJobLeaseLost(string Id);

public readonly union AppJobScheduleOutcome(AppJobScheduled, AppJobDuplicate, AppJobLimitExceeded, HostFailure);
public readonly union AppJobGetOutcome(AppJobRecord, AppJobNotFound, HostFailure);
public readonly union AppJobCancelOutcome(AppJobCancelled, AppJobNotFound, AppJobNotCancellable, HostFailure);
public readonly union AppJobClaimOutcome(AppJobClaimBatch, HostFailure);
public readonly union AppJobCompleteOutcome(AppJobCompleted, AppJobLeaseLost, HostFailure);
public readonly union AppJobFailOutcome(AppJobRetryScheduled, AppJobFailed, AppJobLeaseLost, HostFailure);
public readonly union AppJobExtendOutcome(AppJobExtended, AppJobLeaseLost, HostFailure);

internal static class AppExportNames
{
    private static readonly SearchValues<char> TailChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789_");

    public static bool IsValid(string? name) =>
        name is { Length: >= 1 and <= 64 }
        && name[0] is >= 'a' and <= 'z'
        && name.AsSpan(1).IndexOfAnyExcept(TailChars) < 0;
}
