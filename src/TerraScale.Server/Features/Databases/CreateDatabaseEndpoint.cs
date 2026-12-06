using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class CreateDatabaseEndpoint(RequestAuth auth, SystemStore systemStore, BillingStore billingStore, AuditStore audit) : Endpoint<CreateDatabaseRequest, IResult>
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
        Produces<DatabaseInfo>(StatusCodes.Status201Created);
    }

    public override async ValueTask<IResult> HandleAsync(CreateDatabaseRequest request, CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await CheckQuotaAsync(granted.Project, request.Name, cancellationToken),
        };
    }

    private async ValueTask<IResult> CheckQuotaAsync(ProjectInfo project, string? name, CancellationToken cancellationToken)
    {
        if (name is null)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "name is required.");
        }

        using var gate = await billingStore.AcquireOwnerQuotaGateAsync(project.OwnerId, cancellationToken);
        var quota = await billingStore.CheckDatabaseQuotaAsync(project.OwnerId, project.Id, cancellationToken);
        return quota switch
        {
            QuotaAvailable => await CreateAsync(project.Id, name, cancellationToken),
            PlanLimitExceeded exceeded => PlanQuotaHttp.Exceeded(exceeded),
            BillingStorageError s => PlanQuotaHttp.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> CreateAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        var res = await systemStore.CreateDatabaseAsync(projectId, name, cancellationToken);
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
            SystemConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", c.Message),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }
}
