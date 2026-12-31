using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Hosting.GitHub;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Hosting.Rollouts;

public sealed class PreviewDataEndpoint(RequestAuth auth, FleetKeyAccess fleet) : Endpoint<PreviewDataRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/previews/data");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Prepare preview data");
        Description("Start or poll copies of the databases used by a preview.");
        Produces<PreviewDataResponse>(202);
    }

    public override async ValueTask<IResult> HandleAsync(PreviewDataRequest request, CancellationToken cancellationToken)
    {
        var app = DatabaseAccess.RouteValue(HttpContext, "app");
        var access = await Abuse.AppDeploymentAccess.AuthorizeAsync(auth, HttpContext, app, cancellationToken);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess when GitHubTrustStore.PreviewFor(HttpContext) is { } grant && grant.Key != request.Key =>
                RequestAuth.ErrorResult(403, "preview_key", "Use the preview key for this pull request."),
            AuthorizedProjectAccess when fleet.CheckPreviewUpgrade(HttpContext) is { } blocked => blocked,
            AuthorizedProjectAccess granted => await PrepareAsync(granted.Project, app, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> PrepareAsync(ProjectInfo project, string app, PreviewDataRequest request, CancellationToken ct)
    {
        if (GitHubTrustStore.PreviewFor(HttpContext) is { } grant)
        {
            request = request with { Data = grant.Data };
        }
        if (request.Data == "copy" && !await PreviewRights.CanCopyAsync(auth, HttpContext, project, ct))
        {
            return RequestAuth.ErrorResult(403, "copy_denied", "Use a project admin credential to copy production data.");
        }
        return HttpContext.RequestServices.GetService<PreviewDataService>() is { } service
            ? await service.PrepareAsync(HttpContext, project, app, request, ct)
            : AppEndpointSupport.Disabled();
    }
}

public sealed class DeletePreviewByKeyEndpoint(RequestAuth auth, AppRolloutService? rollouts = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/apps/{app}/previews/keys/{key}");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Delete a preview by key");
        Description("Remove a preview and its data. Safe to repeat.");
        Produces<DeletedAppPreviewResponse>(200);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var app = DatabaseAccess.RouteValue(HttpContext, "app");
        var key = DatabaseAccess.RouteValue(HttpContext, "key");
        var access = await Abuse.AppDeploymentAccess.AuthorizeAsync(auth, HttpContext, app, cancellationToken);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess when GitHubTrustStore.PreviewFor(HttpContext) is { } grant && grant.Key != key =>
                RequestAuth.ErrorResult(403, "preview_key", "Use the preview key for this pull request."),
            AuthorizedProjectAccess when rollouts is null => AppEndpointSupport.Disabled(),
            AuthorizedProjectAccess granted => await rollouts.DeletePreviewByKeyAsync(new AppKey(granted.Project.Id, app), key, cancellationToken) switch
            {
                DeletedAppPreviewResponse response => Results.Json(response, HostingJson.Options),
                HostingError error => AppEndpointSupport.Error(error),
            },
        };
    }
}
