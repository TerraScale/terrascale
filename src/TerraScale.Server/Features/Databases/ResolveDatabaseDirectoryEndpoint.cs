using TerraScale.Endpoints;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class ResolveDatabaseDirectoryEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    ServerConfig config,
    PeerDiscovery discovery,
    AnalyticsStore? analytics = null,
    ReplicationCoordinator? replication = null) : Endpoint<DatabaseHandlesRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/database-directory/resolve");
        AuthenticateInHandler();
        Tags("Databases");
        Summary("Resolve database handles");
        Description(
            "Resolves up to 32 database names or tenant database handles in one bounded batch with tenant metadata, "
            + "24h traffic and storage state. Requires a project admin session or an admin API key.");
        Produces<DatabaseDirectoryPage>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(DatabaseHandlesRequest request, CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await HandleAuthorizedAsync(granted.Project, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> HandleAuthorizedAsync(
        ProjectInfo project,
        DatabaseHandlesRequest? request,
        CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        var includeSystem = !PlatformIdentity.IsPlatformProject(project.Id)
            || caller switch
            {
                AuthenticatedUser user => string.Equals(user.UserId, project.OwnerId, StringComparison.Ordinal),
                AuthenticatedApiKey => false,
                UnauthorizedCaller => false,
            };
        if (PlatformIdentity.IsPlatformProject(project.Id) && !includeSystem)
        {
            return RequestAuth.ErrorResult(
                StatusCodes.Status403Forbidden,
                "platform_owner_only",
                "Only the signed-in platform owner can inspect platform databases.");
        }

        if (request is null || request.Names is null)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "names is required.");
        }

        var outcome = await systemStore.ResolveDatabaseHandlesAsync(project.Id, request.Names, includeSystem, cancellationToken);
        return outcome switch
        {
            SystemValidation invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            SystemStorageError error => RequestAuth.StorageErrorResult(error.Message),
            DatabaseDirectorySlice slice => await DatabaseDirectoryEnricher.EnrichAndRespondAsync(
                systemStore,
                config,
                discovery,
                analytics,
                replication,
                project.Id,
                slice,
                cancellationToken),
        };
    }
}
