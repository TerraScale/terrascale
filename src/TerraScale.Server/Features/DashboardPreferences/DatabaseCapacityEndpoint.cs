using TerraScale.Endpoints;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.DashboardPreferences;

public sealed record DatabaseCapacity(long? Used, long? Limit);

public sealed class DatabaseCapacityEndpoint(RequestAuth auth, BillingStore billing) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/dashboard/database-capacity");
        AuthenticateInHandler();
        Tags("Dashboard");
        Summary("Get database capacity");
        Description("Returns reserved database slots and the project limit for a console session. Both are omitted for unlimited plans.");
        Produces<DatabaseCapacity>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await billing.CheckDatabaseQuotaAsync(granted.Project.OwnerId, granted.Project.Id, cancellationToken) switch
            {
                QuotaAvailable { Limit: long.MaxValue } => Results.Json(new DatabaseCapacity(null, null), ServerJson.Options),
                QuotaAvailable available => Results.Json(new DatabaseCapacity(available.Used, available.Limit), ServerJson.Options),
                PlanLimitExceeded full => Results.Json(new DatabaseCapacity(full.Used, full.Limit), ServerJson.Options),
                BillingStorageError error => RequestAuth.StorageErrorResult(error.Message),
            },
        };
    }
}
