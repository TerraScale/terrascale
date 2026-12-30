using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Consistency;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Databases;

public sealed class CreateDatabaseEndpoint(
    RequestAuth auth, FeatureGateStore features,
    SystemStore systemStore,
    BillingStore billingStore,
    AuditStore audit,
    ServerConfig config,
    PeerDiscovery discovery,
    TenantAuthorityDatabases coordinated,
    TenantAudit tenantAudit,
    StrongAuthority strong) : Endpoint<CreateDatabaseRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases");
        Alias("/databases");
        AuthenticateInHandler();
        Tags("Databases");
        Summary("Create database");
        Description("Creates a database in the project. Requires the admin scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<DatabaseInfo>(StatusCodes.Status201Created);
    }

    public override async ValueTask<IResult> HandleAsync(CreateDatabaseRequest request, CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await PlatformFeatures.RunAsync(
                features, PlatformFeatures.Databases, granted.Project.OwnerId, () => ValidateAndCheckQuotaAsync(granted.Project, request, cancellationToken), cancellationToken),
        };
    }

    private async ValueTask<IResult> ValidateAndCheckQuotaAsync(ProjectInfo project, CreateDatabaseRequest request, CancellationToken cancellationToken)
    {
        if (request.Name is null)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "name is required.");
        }

        if (request.Name.Trim().StartsWith(TenantIdentity.DatabasePrefix, StringComparison.Ordinal))
        {
            return RequestAuth.ErrorResult(
                StatusCodes.Status400BadRequest,
                "validation_error",
                $"Database names starting with '{TenantIdentity.DatabasePrefix}' are reserved for tenant databases.");
        }

        var consistency = request.Consistency ?? DatabaseConsistency.Eventual;
        if (!DatabaseConsistency.IsKnown(consistency))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "consistency must be 'eventual', 'regional' or 'strong'.");
        }

        var wantsStrong = consistency is not DatabaseConsistency.Eventual;
        if (wantsStrong && !string.Equals(Environment.GetEnvironmentVariable("TS_STRONG_DATABASES"), "true", StringComparison.Ordinal))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status409Conflict, StrongAuthority.NotOfferedCode, "Regional and strong consistency are not available for new databases yet. Create the database without consistency, or with 'eventual'.");
        }

        var knownRegions = DatabaseRegions.KnownRegions(config, discovery);
        var resolved = DatabaseRegions.ResolveRequested(request.Regions, knownRegions);
        return resolved switch
        {
            InvalidDatabaseRegions invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            ResolvedDatabaseRegions regions => await systemStore.GetTenancySettingsAsync(project.Id, cancellationToken) switch
            {
                TenancySettings { PersonalDatabases: false, Types.Count: 0 } =>
                    await CheckQuotaAsync(project, request.Name, regions.Regions, request.Regions is null, FirstRunContract.Requested(HttpContext.Request.Headers), consistency, cancellationToken),
                TenancySettings when wantsStrong => RequestAuth.ErrorResult(
                    StatusCodes.Status409Conflict, StrongAuthority.NotOfferedCode, "Projects with tenant databases cannot create strongly consistent databases yet."),
                TenancySettings => await CoordinatedCreateAsync(project, request.Name, request.Regions, cancellationToken),
                SystemStorageError error => RequestAuth.StorageErrorResult(error.Message),
            },
        };
    }

    private async ValueTask<IResult> CoordinatedCreateAsync(
        ProjectInfo project,
        string name,
        IReadOnlyList<string>? regions,
        CancellationToken cancellationToken)
    {
        var actor = await tenantAudit.ActorAsync(HttpContext, cancellationToken);
        var created = await coordinated.CreateAsync(project, name, regions, actor, cancellationToken);
        return created switch
        {
            DatabaseInfo db => Results.Json(db, ServerJson.Options, statusCode: StatusCodes.Status201Created),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            SystemConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", c.Message),
            TenancyFeatureDisabled => PlatformFeatures.Disabled(),
            PlanLimitExceeded exceeded => PlanQuotaHttp.Exceeded(exceeded),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
            TenancyAuthorityUnavailable unavailable => TenancyHttp.AuthorityUnavailable(unavailable),
        };
    }

    private async ValueTask<IResult> CheckQuotaAsync(
        ProjectInfo project,
        string name,
        IReadOnlyList<string> regions,
        bool useDefault,
        bool firstRun,
        string consistency,
        CancellationToken cancellationToken)
    {
        using var gate = await billingStore.AcquireOwnerQuotaGateAsync(project.OwnerId, cancellationToken);
        var quota = await billingStore.CheckDatabaseQuotaAsync(project.OwnerId, project.Id, cancellationToken);
        return quota switch
        {
            QuotaAvailable plan when PlanLimits.RegionsFor(plan.PlanSlug) is { } limit && regions.Count > limit && !useDefault =>
                PlanQuotaHttp.Exceeded(billingStore.MarkAssignedPlan(project.OwnerId, project.Id, new PlanLimitExceeded("regions_per_database", plan.PlanSlug, limit, regions.Count))),
            QuotaAvailable plan when PlanLimits.RegionsFor(plan.PlanSlug) is { } limit && regions.Count > limit =>
                await CreateAsync(project.Id, name, regions.OrderByDescending(region => string.Equals(region, config.Region, StringComparison.OrdinalIgnoreCase)).Take(limit).ToArray(), firstRun, consistency, cancellationToken),
            QuotaAvailable => await CreateAsync(project.Id, name, regions, firstRun, consistency, cancellationToken),
            PlanLimitExceeded exceeded => await systemStore.GetDatabaseByNameAsync(project.Id, name.Trim(), cancellationToken) switch
            {
                DatabaseInfo existing => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", $"Database '{existing.Name}' already exists in project."),
                SystemNotFound => PlanQuotaHttp.Exceeded(exceeded),
                SystemStorageError error => RequestAuth.StorageErrorResult(error.Message),
            },
            BillingStorageError s => PlanQuotaHttp.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> CreateAsync(
        string projectId,
        string name,
        IReadOnlyList<string> regions,
        bool firstRun,
        string consistency,
        CancellationToken cancellationToken)
    {
        if (consistency is not DatabaseConsistency.Eventual && await strong.WhyNotOfferedAsync(regions, consistency, cancellationToken) is { } reason)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status409Conflict, StrongAuthority.NotOfferedCode, reason);
        }

        var createLocalFile = DatabaseRegions.AllowsRegion(regions, config.Region);
        var res = await systemStore.CreateDatabaseAsync(projectId, name, regions, createLocalFile, cancellationToken, firstRun, consistency);
        return res switch
        {
            DatabaseInfo db => await audit.RecordedAsync(
                HttpContext,
                Results.Json(db, ServerJson.Options, statusCode: StatusCodes.Status201Created),
                projectId,
                AuditActions.DatabaseCreated,
                AuditTargets.Database,
                db.Name,
                AuditStore.Details(("id", db.Id))),
            SystemConflict c when firstRun => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, FirstRunContract.DatabaseExistsCode, c.Message),
            SystemConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", c.Message),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }
}
