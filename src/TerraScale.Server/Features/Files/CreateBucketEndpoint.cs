using TerraScale.Endpoints;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed class CreateBucketEndpoint(
    RequestAuth auth,
    TenantCatalog tenants,
    TenantAudit tenantAudit,
    FileCatalogStore catalog,
    BillingStore billingStore,
    AuditStore audit) : Endpoint<CreateBucketRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/buckets");
        Alias("/buckets");
        Alias("/tenants/{tenantId}/buckets");
        Alias("/projects/{projectId}/tenants/{tenantId}/buckets");
        AuthenticateInHandler();
        Tags("Files");
        Metadata(FileRouteMetadata.Instance);
        Summary("Create bucket");
        Description("Creates an object storage bucket in the project. Requires the admin scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<BucketInfo>(StatusCodes.Status201Created);
    }

    public override async ValueTask<IResult> HandleAsync(CreateBucketRequest request, CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeFilesAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await CheckQuotaAsync(granted.Project, request?.Name ?? string.Empty, cancellationToken),
        };
    }

    private async ValueTask<IResult> CheckQuotaAsync(ProjectInfo project, string name, CancellationToken cancellationToken)
    {
        if (FileScope.Reserved(name.Trim()))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "This bucket name is reserved.");
        }

        if (FileScope.TenantId(HttpContext) is { } tenantId)
        {
            return await tenants.CreateBucketAsync(project, tenantId, name.Trim(), await tenantAudit.ActorAsync(HttpContext, cancellationToken), cancellationToken) switch
            {
                BucketInfo bucket => Results.Json(bucket, ServerJson.Options, statusCode: StatusCodes.Status201Created),
                SystemValidation invalid => TenancyHttp.Invalid(invalid),
                SystemNotFound missing => TenancyHttp.NotFound(missing),
                SystemConflict conflict => TenancyHttp.Conflict(conflict),
                PlanLimitExceeded exceeded => PlanQuotaHttp.Exceeded(exceeded),
                SystemStorageError error => TenancyHttp.Storage(error),
                TenancyAuthorityUnavailable unavailable => TenancyHttp.AuthorityUnavailable(unavailable),
            };
        }

        using var gate = await billingStore.AcquireOwnerQuotaGateAsync(project.OwnerId, cancellationToken);
        var quota = await billingStore.CheckBucketQuotaAsync(project.OwnerId, project.Id, cancellationToken);
        return quota switch
        {
            QuotaAvailable => await CreateAsync(project.Id, name.Trim(), cancellationToken),
            PlanLimitExceeded exceeded => PlanQuotaHttp.Exceeded(exceeded),
            BillingStorageError s => PlanQuotaHttp.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> CreateAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        var res = await catalog.CreateBucketAsync(projectId, name, cancellationToken);
        return res switch
        {
            FileBucketRecord b => await audit.RecordedAsync(
                HttpContext,
                Results.Json(b.ToBucketInfo(), ServerJson.Options, statusCode: StatusCodes.Status201Created),
                projectId,
                AuditActions.BucketCreated,
                AuditTargets.Bucket,
                b.Name),
            FileCatalogConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", c.Message),
            FileCatalogValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            FileCatalogStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
