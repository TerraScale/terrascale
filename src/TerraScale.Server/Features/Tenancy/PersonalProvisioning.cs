using System.Buffers;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.DashboardPreferences;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public sealed record PersonalDatabaseQuery(
    string App,
    string UserId,
    string? Name = null,
    string? Environment = null,
    string? Service = null);

public sealed class PersonalProvisioning(
    TenantCatalog catalog,
    PersonalTenantJobs jobs,
    PersonalTenants tenants,
    SystemStore systemStore,
    TimeProvider timeProvider)
{
    public const string DefaultDatabaseName = "main";

    private const int MaxIdentifierLength = 128;
    private const string FallbackDisplayName = "Personal tenant";
    private const string UnknownMessage = "No personal database is available for this app user.";
    private const string MissingIssueMessage = "No provisioning issue was found.";

    private static readonly SearchValues<char> LowerHex = SearchValues.Create("0123456789abcdef");

    private static readonly TimeSpan MinRetryAfter = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DueRetryAfter = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromHours(1);

    private readonly union SpecMatch(TenantDatabaseSpec, PersonalDatabasesDisabled, SystemNotFound);

    public async ValueTask<PersonalDatabaseLookup> GetDatabaseAsync(ProjectInfo project, PersonalDatabaseQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(query);
        if (!IsIdentifier(query.App) || !IsIdentifier(query.UserId))
        {
            return new SystemNotFound(UnknownMessage);
        }

        var normalized = TenancyRules.NormalizeSpec(new TenantDatabaseSpec(
            query.Name ?? DefaultDatabaseName,
            query.Environment ?? TenancyRules.DefaultEnvironment,
            query.Service ?? TenancyRules.DefaultService));
        return normalized switch
        {
            SystemValidation invalid => invalid,
            TenantDatabaseSpec spec => await FindAsync(project, query, spec, cancellationToken),
        };
    }

    public async ValueTask<PersonalIssuePageOutcome> ListIssuesAsync(string projectId, int? limit, string? cursor, CancellationToken cancellationToken)
    {
        if (limit is < 1 or > TenancyRules.MaxPageSize)
        {
            return new SystemValidation($"limit must be an integer between 1 and {TenancyRules.MaxPageSize}.");
        }

        var token = cursor?.Trim() is { Length: > 0 } trimmed ? trimmed : null;
        if (token is { Length: > TenancyRules.MaxCursorLength })
        {
            return new SystemValidation("cursor is invalid.");
        }

        var page = await jobs.PageAsync(projectId, limit ?? TenancyRules.DefaultPageSize, token, cancellationToken);
        return page switch
        {
            PersonalTenantJobPage found => new ProvisioningIssuePage([.. found.Items.Select(ToIssue)], found.NextCursor),
            SystemValidation invalid => invalid,
            SystemStorageError error => error,
        };
    }

    public async ValueTask<PersonalIssueLookup> RetryAsync(string projectId, string issueId, CancellationToken cancellationToken)
    {
        if (!IsIssueId(issueId))
        {
            return new SystemNotFound(MissingIssueMessage);
        }

        var found = await jobs.GetAsync(issueId, cancellationToken);
        return found switch
        {
            PersonalTenantJob job when string.Equals(job.Signal.ProjectId, projectId, StringComparison.Ordinal) =>
                await ReviveAsync(job, cancellationToken),
            PersonalTenantJob or SystemNotFound => new SystemNotFound(MissingIssueMessage),
            SystemStorageError error => error,
        };
    }

    private async ValueTask<PersonalIssueLookup> ReviveAsync(PersonalTenantJob job, CancellationToken cancellationToken)
    {
        var revived = await jobs.ReviveAsync(job, cancellationToken);
        return revived switch
        {
            PersonalTenantJobRevived done => Requeued(done),
            SystemNotFound => new SystemNotFound(MissingIssueMessage),
            SystemStorageError error => error,
        };
    }

    private ProvisioningIssue Requeued(PersonalTenantJobRevived revived)
    {
        if (revived.Changed)
        {
            tenants.Requeue(revived.Job.Signal);
        }

        return ToIssue(revived.Job);
    }

    private async ValueTask<PersonalDatabaseLookup> FindAsync(
        ProjectInfo project,
        PersonalDatabaseQuery query,
        TenantDatabaseSpec requested,
        CancellationToken cancellationToken)
    {
        var settings = await catalog.GetSettingsAsync(project.Id, cancellationToken);
        return settings switch
        {
            TenancySettings current => Match(current, requested) switch
            {
                TenantDatabaseSpec spec => await FindInTenantAsync(project.Id, PersonalExternalIdOf(project.Id, query), spec, cancellationToken),
                PersonalDatabasesDisabled disabled => disabled,
                SystemNotFound notFound => notFound,
            },
            SystemStorageError error => error,
        };
    }

    private async ValueTask<PersonalDatabaseLookup> FindInTenantAsync(string projectId, string externalId, TenantDatabaseSpec spec, CancellationToken cancellationToken)
    {
        var jobId = TenantIdentity.TenantId(projectId, TenancyRules.PersonType, externalId);
        return await systemStore.FindPersonalTenantAsync(projectId, externalId, cancellationToken) switch
        {
            TenantInfo tenant => await ResolveAsync(projectId, tenant.Id, jobId, spec, cancellationToken),
            SystemNotFound => await PendingAsync(projectId, jobId, cancellationToken),
            SystemStorageError error => error,
        };
    }

    private async ValueTask<PersonalDatabaseLookup> ResolveAsync(string projectId, string tenantId, string jobId, TenantDatabaseSpec spec, CancellationToken cancellationToken)
    {
        var database = await systemStore.GetDatabaseByIdAsync(projectId, TenantIdentity.DatabaseId(projectId, tenantId, spec), cancellationToken);
        return database switch
        {
            DatabaseInfo found => TenantAccess.Verify(projectId, found) switch
            {
                VerifiedTenantBinding bound when string.Equals(bound.Binding.TenantId, tenantId, StringComparison.Ordinal) => found,
                VerifiedTenantBinding or OrdinaryDatabaseBinding or TenantBindingMismatch =>
                    new SystemStorageError("The personal database binding does not match its tenant."),
            },
            SystemNotFound => await PendingAsync(projectId, jobId, cancellationToken),
            SystemStorageError error => error,
        };
    }

    private async ValueTask<PersonalDatabaseLookup> PendingAsync(string projectId, string jobId, CancellationToken cancellationToken)
    {
        var job = await jobs.GetAsync(jobId, cancellationToken);
        return job switch
        {
            PersonalTenantJob found when !string.Equals(found.Signal.ProjectId, projectId, StringComparison.Ordinal) =>
                new SystemNotFound(UnknownMessage),
            PersonalTenantJob { State: PersonalTenantJobs.BlockedState } blocked =>
                new PersonalDatabaseBlocked(PersonalIssueReasons.Describe(blocked.Reason, true)),
            PersonalTenantJob pending =>
                new PersonalDatabasePending(PersonalIssueReasons.Describe(pending.Reason, false), RetryAfter(pending)),
            SystemNotFound => new SystemNotFound(UnknownMessage),
            SystemStorageError error => error,
        };
    }

    private TimeSpan RetryAfter(PersonalTenantJob job)
    {
        var wait = job.NextAttemptAt - timeProvider.GetUtcNow();
        if (wait <= TimeSpan.Zero)
        {
            return DueRetryAfter;
        }

        return wait < MinRetryAfter ? MinRetryAfter : wait > MaxRetryAfter ? MaxRetryAfter : wait;
    }

    private static SpecMatch Match(TenancySettings settings, TenantDatabaseSpec requested)
    {
        if (!settings.PersonalDatabases
            || settings.Types.FirstOrDefault(static type => string.Equals(type.Key, TenancyRules.PersonType, StringComparison.Ordinal)) is not { } person)
        {
            return new PersonalDatabasesDisabled("Personal databases are not enabled for this project.");
        }

        return (person.Databases ?? []).FirstOrDefault(spec =>
                string.Equals(spec.Name, requested.Name, StringComparison.Ordinal)
                && string.Equals(spec.Environment, requested.Environment, StringComparison.Ordinal)
                && string.Equals(spec.Service, requested.Service, StringComparison.Ordinal)) is { } configured
            ? configured
            : new SystemNotFound("No personal database with this name, environment and service is configured.");
    }

    private static string PersonalExternalIdOf(string projectId, PersonalDatabaseQuery query)
    {
        var appId = PlatformIdentity.IsPlatformProject(projectId)
            && string.Equals(query.App, DashboardPreferencesSchema.ConsoleAppId, StringComparison.Ordinal)
                ? DashboardPreferencesSchema.ConsoleAppId
                : new AppKey(projectId, query.App).Id;
        return TenantIdentity.PersonalExternalId(appId, query.UserId);
    }

    private static ProvisioningIssue ToIssue(PersonalTenantJob job) =>
        new(
            job.TenantId,
            job.TenantId,
            IssueName(job.Signal),
            job.State,
            PersonalIssueReasons.Describe(job.Reason, job.State == PersonalTenantJobs.BlockedState),
            job.Attempts,
            job.NextAttemptAt);

    private static string IssueName(PersonalTenantSignal signal)
    {
        var cleaned = string.Concat(signal.DisplayName.Trim().Where(static character => !char.IsControl(character)));
        var name = cleaned.Length > 0 ? cleaned : signal.Email is { Length: > 0 } email ? email : FallbackDisplayName;
        return name.Length <= TenancyRules.MaxDisplayNameLength ? name : name[..TenancyRules.MaxDisplayNameLength].TrimEnd();
    }

    private static bool IsIdentifier(string? value) =>
        value is { Length: > 0 and <= MaxIdentifierLength }
        && !value.AsSpan().ContainsAnyInRange('\u0000', '\u001f')
        && !value.Contains('\u007f', StringComparison.Ordinal);

    private static bool IsIssueId(string? value) =>
        value is { Length: 32 } && value.AsSpan().IndexOfAnyExcept(LowerHex) < 0;
}
