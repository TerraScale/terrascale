using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public sealed record PersonalTenantSignal(string ProjectId, string AppId, string UserId, string DisplayName, string? Email);

public readonly record struct PersonalTenantReady(string TenantId);

public readonly record struct PersonalTenantSkipped(string Reason);

public readonly record struct PersonalTenantRetry(string Reason, bool Blocked);

public readonly union PersonalTenantOutcome(PersonalTenantReady, PersonalTenantSkipped, PersonalTenantRetry);

public readonly record struct PersonalTenantErased;

public readonly union PersonalTenantEraseOutcome(PersonalTenantErased, SystemStorageError);

public sealed record PersonalTenantJob(string TenantId, PersonalTenantSignal Signal, int Attempts);

public readonly union PersonalTenantJobsOutcome(IReadOnlyList<PersonalTenantJob>, SystemStorageError);

public readonly record struct PersonalTenantJobsReady;

public readonly union PersonalTenantSchemaOutcome(PersonalTenantJobsReady, SystemStorageError);

public readonly record struct PersonalBackfillProgress(string? Cursor, bool Completed);

public readonly union PersonalBackfillOutcome(PersonalBackfillProgress, SystemStorageError);

public readonly record struct PersonalTenantJobSaved;

public readonly union PersonalTenantJobWriteOutcome(PersonalTenantJobSaved, SystemStorageError);
