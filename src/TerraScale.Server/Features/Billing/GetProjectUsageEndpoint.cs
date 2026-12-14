using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed class GetProjectUsageEndpoint(RequestAuth auth, BillingStore billingStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/usage");
        Alias("/usage");
        AuthenticateInHandler();
        Tags("Billing");
        Summary("Get project usage");
        Description("Returns a project's plan, resource counts and usage. monthlyRequests counts database operations against the owner's allowance for the current UTC calendar month (yyyy-MM). The storage limit is shared across the owner's projects. Requires the read scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
        Produces<ProjectUsageResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await LoadUsageAsync(granted.Project, cancellationToken),
        };
    }

    private async ValueTask<IResult> LoadUsageAsync(ProjectInfo project, CancellationToken cancellationToken)
    {
        var usage = await billingStore.GetProjectUsageAsync(project.Id, project.OwnerId, cancellationToken);
        return usage switch
        {
            ProjectUsageResponse response => Results.Json(response, ServerJson.Options),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
