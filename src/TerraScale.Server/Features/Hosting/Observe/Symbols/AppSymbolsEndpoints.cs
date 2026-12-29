using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Observe.Symbols;

public sealed class PutReleaseSymbolsEndpoint(
    RequestAuth auth,
    AppReleaseStore? releases = null,
    AppSymbolStore? symbols = null) : Endpoint<PutReleaseSymbolsRequest, IResult>
{
    public override void Configure()
    {
        Put("/projects/{projectId}/apps/{app}/releases/{version}/symbols");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Attach release symbols");
        Description("Validates and attaches private, content-addressed symbol blobs (Wasm name/DWARF sidecars and TypeScript/browser source maps) to a release. Symbol files are never served to visitors. Requires the apps:deploy scope for API keys.");
        Produces<AppReleaseSymbols>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status413PayloadTooLarge);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(PutReleaseSymbolsRequest request, CancellationToken cancellationToken)
    {
        if (releases is null || symbols is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await AttachAsync(releases, symbols, granted.Project.Id, request, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> AttachAsync(
        AppReleaseStore releaseStore,
        AppSymbolStore symbolStore,
        string projectId,
        PutReleaseSymbolsRequest request,
        CancellationToken cancellationToken)
    {
        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        var version = DatabaseAccess.RouteValue(HttpContext, "version");
        if (!AppOrigins.IsValidName(key.Name) || !AppOrigins.IsValidVersion(version))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_app", "Invalid application name or release version.");
        }

        var appResult = await releaseStore.GetAsync(key, cancellationToken).ConfigureAwait(false);
        switch (appResult)
        {
            case AppReleaseAppRecord record when record.Releases.Any(r => r.Version == version):
                break;
            case AppReleaseAppRecord:
                return AppEndpointSupport.Error(HostingError.Missing());
            case HostingError error:
                return AppEndpointSupport.Error(error);
        }

        return await symbolStore.PutAsync(key, version, request.Symbols, cancellationToken).ConfigureAwait(false) switch
        {
            AppReleaseSymbols saved => Results.Json(saved, HostingJson.Options),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }
}

public sealed class GetReleaseSymbolsEndpoint(
    RequestAuth auth,
    AppSymbolStore? symbols = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/releases/{version}/symbols");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List release symbol metadata");
        Description("Returns symbol file metadata attached to a release. Raw symbol file contents are private and never returned. Requires apps:read or metrics:read scope for API keys.");
        Produces<AppReleaseSymbols>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (symbols is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await GetAsync(symbols, granted.Project.Id, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> GetAsync(
        AppSymbolStore symbolStore,
        string projectId,
        CancellationToken cancellationToken)
    {
        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        var version = DatabaseAccess.RouteValue(HttpContext, "version");
        return await symbolStore.GetAsync(key, version, cancellationToken).ConfigureAwait(false) switch
        {
            AppReleaseSymbols found => Results.Json(found, HostingJson.Options),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }
}

public sealed class DeleteReleaseSymbolsEndpoint(
    RequestAuth auth,
    AppSymbolStore? symbols = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/apps/{app}/releases/{version}/symbols");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Delete release symbols");
        Description("Removes symbol metadata and deletes any unreferenced symbol blobs for a release. Requires the apps:deploy scope for API keys.");
        Produces(StatusCodes.Status204NoContent);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (symbols is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await DeleteAsync(symbols, granted.Project.Id, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> DeleteAsync(
        AppSymbolStore symbolStore,
        string projectId,
        CancellationToken cancellationToken)
    {
        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        var version = DatabaseAccess.RouteValue(HttpContext, "version");
        return await symbolStore.DeleteReleaseAsync(key, version, cancellationToken).ConfigureAwait(false) switch
        {
            HostingSuccess => Results.NoContent(),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }
}
