using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

public sealed class CreateAppReleaseEndpoint(RequestAuth auth, FleetKeyAccess fleet, AuditStore audit, AppReleaseService? releases = null)
    : Endpoint<CreateAppReleaseRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/releases");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Create app release");
        Description("Validates the manifest, blobs, core WebAssembly header and asset index, runs preflight, and atomically activates the release. Requires the apps:deploy scope for API keys.");
        Produces<HostedReleaseAppInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CreateAppReleaseRequest request, CancellationToken cancellationToken)
    {
        if (releases is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var access = await Abuse.AppDeploymentAccess.AuthorizeAsync(auth, HttpContext, DatabaseAccess.RouteValue(HttpContext, "app"), cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess when await fleet.CheckAppUpgradeAsync(HttpContext) is { } blocked => blocked,
            AuthorizedProjectAccess granted => await CreateAsync(releases, granted.Project.Id, request, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> CreateAsync(
        AppReleaseService service,
        string projectId,
        CreateAppReleaseRequest request,
        CancellationToken cancellationToken)
    {
        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        return await service.CreateReleaseAsync(key, request, cancellationToken).ConfigureAwait(false) switch
        {
            HostedReleaseAppInfo info => await audit.RecordedAsync(
                HttpContext,
                Results.Json(info, HostingJson.Options),
                key.ProjectId,
                AuditActions.AppDeployed,
                AuditTargets.App,
                key.Name).ConfigureAwait(false),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }
}
