using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Management;

internal sealed class GetAppRoutesEndpoint(
    RequestAuth auth,
    AppReleaseStore? releases = null,
    ResolveAppLimits? resolveLimits = null,
    AppOrigins? origins = null,
    AppDomainStore? domains = null,
    AppRoutes? routes = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/routes");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List app routes");
        Description("Lists the routes declared in the app's active release manifest together with their effective serving state (active, waiting_verification, or overridden). Requires Viewer, or apps:read for API keys.");
        Produces<AppRoutesResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (releases is null || resolveLimits is null || origins is null)
        {
            return ValueTask.FromResult(AppEndpointSupport.Disabled());
        }

        return AppManagementSupport.WithAppAsync(HttpContext, auth, releases, async (key, record) =>
        {
            var manifestResult = await AppManagementSupport.LoadActiveManifestAsync(record, resolveLimits, cancellationToken).ConfigureAwait(false);
            if (manifestResult is not AppManifest manifest)
            {
                return AppEndpointSupport.Error(manifestResult switch
                {
                    HostingError error => error,
                    AppManifest => HostingError.Failed(),
                });
            }

            var projectDomains = domains is null
                ? null
                : await domains.ListProjectAsync(key.ProjectId, cancellationToken, includeClaims: true).ConfigureAwait(false) switch
                {
                    AppDomainSet set => set,
                    AppDomainError => null,
                };

            var items = new AppRouteStatusItem[manifest.Routes.Count];
            for (var i = 0; i < manifest.Routes.Count; i++)
            {
                items[i] = await EvaluateRouteAsync(key, manifest.Routes[i], projectDomains, cancellationToken).ConfigureAwait(false);
            }

            return Results.Json(new AppRoutesResponse(record.Version, origins.Url(key), items), HostingJson.Options);
        }, cancellationToken);
    }

    private async ValueTask<AppRouteStatusItem> EvaluateRouteAsync(
        AppKey key,
        AppRouteBinding route,
        AppDomainSet? projectDomains,
        CancellationToken cancellationToken)
    {
        var host = route.Host.TrimEnd('.').ToLowerInvariant();
        var path = string.IsNullOrEmpty(route.Path) ? "/" : route.Path;
        var tenant = route.Tenant == AppTenantMode.Subdomain ? "subdomain" : "none";

        if (routes is not null && routes.OperatorManages(host))
        {
            var probeHost = host.StartsWith("*.", StringComparison.Ordinal) ? $"probe.{host[2..]}" : host;
            var match = routes.Resolve(probeHost, path, out _);
            var expectedPrefix = path == "/" ? "" : path;
            if (match is not null && match.Key == key && match.Prefix == expectedPrefix)
            {
                return new AppRouteStatusItem(host, path, tenant, route.Reserved, AppRouteStates.Active, AppRouteSources.Operator, null, null, null);
            }

            var conflictApp = match is not null && match.Key.ProjectId == key.ProjectId ? match.Key.Name : null;
            return new AppRouteStatusItem(
                host,
                path,
                tenant,
                route.Reserved,
                AppRouteStates.Overridden,
                AppRouteSources.Operator,
                "An operator route manages this host and takes precedence.",
                conflictApp,
                null);
        }

        if (projectDomains is not null)
        {
            var record = projectDomains.Records.FirstOrDefault(r =>
                string.Equals(r.Host, host, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.Path, path, StringComparison.Ordinal));
            if (record is not null && !string.Equals(record.App, key.Name, StringComparison.Ordinal))
            {
                return new AppRouteStatusItem(
                    host,
                    path,
                    tenant,
                    route.Reserved,
                    AppRouteStates.Overridden,
                    AppRouteSources.Domain,
                    $"This host and path is bound to app '{record.App}' in this project.",
                    record.App,
                    null);
            }
        }

        if (domains is not null)
        {
            var claim = await FindClaimAsync(host, projectDomains, cancellationToken).ConfigureAwait(false);
            if (claim is not null)
            {
                if (string.Equals(claim.ProjectId, key.ProjectId, StringComparison.Ordinal))
                {
                    return new AppRouteStatusItem(host, path, tenant, route.Reserved, AppRouteStates.Active, AppRouteSources.Domain, null, null, claim.VerifiedAt);
                }

                return new AppRouteStatusItem(
                    host,
                    path,
                    tenant,
                    route.Reserved,
                    AppRouteStates.Overridden,
                    AppRouteSources.Domain,
                    "Another project holds the verified domain claim for this host.",
                    null,
                    null);
            }
        }

        return new AppRouteStatusItem(
            host,
            path,
            tenant,
            route.Reserved,
            AppRouteStates.WaitingVerification,
            AppRouteSources.Manifest,
            "Verify ownership of this hostname in app domains to activate this route.",
            null,
            null);
    }

    private async ValueTask<AppDomainClaim?> FindClaimAsync(
        string host,
        AppDomainSet? projectDomains,
        CancellationToken cancellationToken)
    {
        if (projectDomains is not null)
        {
            var cached = projectDomains.Claims.FirstOrDefault(c => string.Equals(c.Host, host, StringComparison.OrdinalIgnoreCase));
            if (cached is not null)
            {
                return cached;
            }
        }

        var direct = await domains!.GetClaimAsync(host, cancellationToken).ConfigureAwait(false);
        if (direct is AppDomainClaim claim)
        {
            return claim;
        }

        var dot = host.IndexOf('.');
        if (dot > 0 && !host.StartsWith("*.", StringComparison.Ordinal))
        {
            var wildcard = "*" + host[dot..];
            var wild = await domains.GetClaimAsync(wildcard, cancellationToken).ConfigureAwait(false);
            if (wild is AppDomainClaim wildClaim)
            {
                return wildClaim;
            }
        }

        return null;
    }
}
