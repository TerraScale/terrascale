using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Queues;

public static class AppTickStates
{
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";

    public static IReadOnlyList<string> All { get; } = [Running, Succeeded, Failed];
}

public sealed record AppTickRecord(
    string Id,
    string ProjectId,
    string AppId,
    string Cron,
    DateTimeOffset SlotAt,
    string State,
    int Attempts,
    string? Owner,
    string? LeaseToken,
    DateTimeOffset? LeaseUntil,
    DateTimeOffset? FinishedAt,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? TenantId = null);

public sealed record AppTickClaimed(AppTickRecord Tick, bool Recovered);
public sealed record AppTickAlreadyClaimed(string Id, string State, string? Owner, DateTimeOffset? LeaseUntil);
public sealed record AppTickExhausted(string Id, int Attempts);
public sealed record AppTickCompleted(string Id);
public sealed record AppTickFailed(string Id, string? LastError);
public sealed record AppTickExtended(string Id, string LeaseToken, DateTimeOffset LeaseUntil);
public sealed record AppTickLeaseLost(string Id);
public sealed record AppTickRecoveredBatch(IReadOnlyList<AppTickRecord> Ticks);
public sealed record AppTickCleaned(int Deleted);

public readonly union AppTickClaimOutcome(AppTickClaimed, AppTickAlreadyClaimed, AppTickExhausted, HostFailure);
public readonly union AppTickCompleteOutcome(AppTickCompleted, AppTickLeaseLost, HostFailure);
public readonly union AppTickFailOutcome(AppTickFailed, AppTickLeaseLost, HostFailure);
public readonly union AppTickExtendOutcome(AppTickExtended, AppTickLeaseLost, HostFailure);
public readonly union AppTickRecoverOutcome(AppTickRecoveredBatch, HostFailure);
public readonly union AppTickCleanupOutcome(AppTickCleaned, HostFailure);
