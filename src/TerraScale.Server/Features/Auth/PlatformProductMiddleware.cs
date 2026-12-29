using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

internal sealed class PlatformProductMiddleware(RequestDelegate next, RequestAuth auth, PlatformProductAccess products)
{
    private static readonly object RegistryAllowed = new();

    internal static bool CanShowRegistry(HttpContext context) => context.Items.ContainsKey(RegistryAllowed);

    public Task InvokeAsync(HttpContext context)
    {
        var route = ProjectAccessPolicy.For(context).Route;
        if (route == "/apps" || route.StartsWith("/apps/", StringComparison.Ordinal)
            || route == "/app-domains" || route.StartsWith("/app-domains/", StringComparison.Ordinal))
        {
            return AuthorizeAsync(context, PlatformFeatures.Apps);
        }

        if (route == "/containers" || route.StartsWith("/containers/", StringComparison.Ordinal))
        {
            var isRegistry = route.EndsWith("/registry", StringComparison.Ordinal) || route.Contains("/registry/", StringComparison.Ordinal);
            return AuthorizeAsync(context, isRegistry ? PlatformFeatures.Registry : PlatformFeatures.Containers);
        }

        return next(context);
    }

    private async Task AuthorizeAsync(HttpContext context, string key)
    {
        var ct = context.RequestAborted;
        var projectId = DatabaseAccess.RouteValue(context, "projectId");
        var access = await auth.DecideProjectAccessAsync(context, projectId, ct);
        await (access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message).ExecuteAsync(context),
            AuthorizedProjectAccess granted => CheckOwnerAsync(context, key, granted.Project.OwnerId),
        });
    }

    private async Task CheckOwnerAsync(HttpContext context, string key, string owner)
    {
        var ct = context.RequestAborted;
        var result = await products.GrantsAsync(owner, ct);
        await (result switch
        {
            ProductGrants grants when grants.Allows(key) => CheckMemberAsync(context, key, owner, grants),
            ProductGrants => RejectAsync(context, false),
            SystemStorageError => RejectAsync(context, true),
        });
    }

    private async Task CheckMemberAsync(HttpContext context, string key, string owner, ProductGrants grants)
    {
        var ct = context.RequestAborted;
        if (grants.Registry && key == PlatformFeatures.Containers)
        {
            context.Items[RegistryAllowed] = true;
        }

        var caller = await auth.ResolveCallerAsync(context, ct);
        await (caller switch
        {
            AuthenticatedUser user when user.UserId != owner => await products.CheckAsync(user.UserId, key, ct) switch
            {
                PlatformFeatureEnabled => next(context),
                PlatformFeatureDisabled => RejectAsync(context, false),
                SystemStorageError => RejectAsync(context, true),
            },
            AuthenticatedUser or AuthenticatedApiKey => next(context),
            UnauthorizedCaller => RejectAsync(context, false),
        });
    }

    private static Task RejectAsync(HttpContext context, bool unavailable)
    {
        ReadCacheHeaders.ApplyNoStore(context.Response);
        return (unavailable
            ? RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "feature_unavailable", "Feature availability could not be checked.")
            : PlatformFeatures.Disabled()).ExecuteAsync(context);
    }
}
