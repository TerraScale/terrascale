using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

public sealed class MissingAppBlobsEndpoint(RequestAuth auth, FleetKeyAccess fleet, AppReleaseService? releases = null)
    : Endpoint<MissingBlobsRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/blobs/missing");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Check missing app blobs");
        Description("Returns the subset of lowercase SHA-256 digests that are not yet stored for the app. Requires the apps:deploy scope for API keys.");
        Produces<MissingBlobsResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(MissingBlobsRequest request, CancellationToken cancellationToken)
    {
        if (releases is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess when await fleet.CheckAppUpgradeAsync(HttpContext) is { } blocked => blocked,
            AuthorizedProjectAccess granted => await CheckAsync(releases, granted.Project.Id, request, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> CheckAsync(
        AppReleaseService service,
        string projectId,
        MissingBlobsRequest request,
        CancellationToken cancellationToken)
    {
        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        return await service.MissingBlobsAsync(key, request.Digests, cancellationToken).ConfigureAwait(false) switch
        {
            IReadOnlyList<string> missing => Results.Json(new MissingBlobsResponse(missing), HostingJson.Options),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }
}
