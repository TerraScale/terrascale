using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public sealed record PersonalTenantSignal(string ProjectId, string AppId, string UserId, string DisplayName, string? Email);

public readonly record struct PersonalTenantReady(string TenantId);

public readonly record struct PersonalTenantSkipped(string Reason);

public readonly record struct PersonalIssueReason(string Code, string Message);

public readonly record struct PersonalTenantRetry(string Reason, bool Blocked, PersonalIssueReason Public);

public readonly union PersonalTenantOutcome(PersonalTenantReady, PersonalTenantSkipped, PersonalTenantRetry);

public readonly record struct PersonalTenantErased;

public readonly union PersonalTenantEraseOutcome(PersonalTenantErased, SystemStorageError);

public sealed record PersonalTenantJob(string TenantId, PersonalTenantSignal Signal, int Attempts)
{
    public string State { get; init; } = PersonalTenantJobs.PendingState;

    public string? Reason { get; init; }

    public DateTimeOffset NextAttemptAt { get; init; }
}

public readonly union PersonalTenantJobLookup(PersonalTenantJob, SystemNotFound, SystemStorageError);

public sealed record PersonalTenantJobPage(IReadOnlyList<PersonalTenantJob> Items, string? NextCursor);

public readonly union PersonalTenantJobPageOutcome(PersonalTenantJobPage, SystemValidation, SystemStorageError);

public readonly record struct PersonalTenantJobRevived(PersonalTenantJob Job, bool Changed);

public readonly union PersonalTenantJobReviveOutcome(PersonalTenantJobRevived, SystemNotFound, SystemStorageError);

public readonly record struct PersonalDatabasesDisabled(string Message);

public readonly record struct PersonalDatabaseBlocked(string Message);

public readonly record struct PersonalDatabasePending(string Message, TimeSpan RetryAfter);

public readonly union PersonalDatabaseLookup(
    DatabaseInfo,
    PersonalDatabasesDisabled,
    PersonalDatabaseBlocked,
    PersonalDatabasePending,
    SystemNotFound,
    SystemValidation,
    SystemStorageError);

public readonly union PersonalIssueLookup(ProvisioningIssue, SystemNotFound, SystemStorageError);

public readonly union PersonalIssuePageOutcome(ProvisioningIssuePage, SystemValidation, SystemStorageError);

public readonly union PersonalTenantJobsOutcome(IReadOnlyList<PersonalTenantJob>, SystemStorageError);

public readonly record struct PersonalTenantJobsReady;

public readonly union PersonalTenantSchemaOutcome(PersonalTenantJobsReady, SystemStorageError);

public readonly record struct PersonalBackfillProgress(string? Cursor, bool Completed);

public readonly union PersonalBackfillOutcome(PersonalBackfillProgress, SystemStorageError);

public readonly record struct PersonalTenantJobSaved;

public readonly union PersonalTenantJobWriteOutcome(PersonalTenantJobSaved, SystemStorageError);
