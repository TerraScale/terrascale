using TerraScale.Endpoints;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed class CreateBucketEndpoint(RequestAuth auth, SystemStore systemStore, BillingStore billingStore) : Endpoint<CreateBucketRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/buckets");
        Alias("/buckets");
        AuthenticateInHandler();
        Tags("Files");
        Summary("Create bucket");
        Description("Creates an object storage bucket in the project. Requires the admin scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<BucketInfo>(StatusCodes.Status201Created);
    }

    public override async ValueTask<IResult> HandleAsync(CreateBucketRequest request, CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await CheckQuotaAsync(granted.Project, request?.Name ?? string.Empty, cancellationToken),
        };
    }

    private async ValueTask<IResult> CheckQuotaAsync(ProjectInfo project, string name, CancellationToken cancellationToken)
    {
        using var gate = await billingStore.AcquireOwnerQuotaGateAsync(project.OwnerId, cancellationToken);
        var quota = await billingStore.CheckBucketQuotaAsync(project.OwnerId, project.Id, cancellationToken);
        return quota switch
        {
            QuotaAvailable => await CreateAsync(project.Id, name, cancellationToken),
            PlanLimitExceeded exceeded => PlanQuotaHttp.Exceeded(exceeded),
            BillingStorageError s => PlanQuotaHttp.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> CreateAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        var res = await systemStore.CreateBucketAsync(projectId, name, cancellationToken);
        return res switch
        {
            BucketInfo b => Results.Json(b, ServerJson.Options, statusCode: StatusCodes.Status201Created),
            SystemConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", c.Message),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
