using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed class GetProjectUsageEndpoint(RequestAuth auth, BillingStore billingStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/usage");
        AuthenticateInHandler();
        Tags("Billing");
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
            ProjectUsageResponse response => Results.Json(response, BillingJsonContext.Default.ProjectUsageResponse),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
