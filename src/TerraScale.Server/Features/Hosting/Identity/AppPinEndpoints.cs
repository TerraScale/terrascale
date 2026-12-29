using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Identity;

internal static class AppPinHttp
{
    internal const string ListRoute = "/projects/{projectId}/apps/{app}/pins";
    internal const string Route = ListRoute + "/{tenantId}";
    internal const string Tag = "Apps";

    internal static IResult Disabled() =>
        RequestAuth.ErrorResult(
            StatusCodes.Status503ServiceUnavailable,
            "app_pins_disabled",
            "App tenant release pins are not enabled on this server.");

    internal static IResult Error(AppPinError error) =>
        RequestAuth.ErrorResult(error.Status, error.Code, error.Message);

    internal static async ValueTask<ProjectAccessOutcome> AuthorizeAsync(
        RequestAuth auth,
        HttpContext context,
        CancellationToken cancellationToken) =>
        await auth.AuthorizeProjectAsync(context, DatabaseAccess.RouteValue(context, "projectId"), cancellationToken).ConfigureAwait(false);

    internal static bool TryReadKey(HttpContext context, string projectId, out AppKey key, out IResult? error)
    {
        var appName = DatabaseAccess.RouteValue(context, "app");
        if (!AppOrigins.IsValidName(appName))
        {
            key = null!;
            error = Error(AppPinError.Invalid("Use 1-32 lowercase letters, digits or hyphens. Start with a letter and end with a letter or digit."));
            return false;
        }

        key = new AppKey(projectId, appName);
        error = null;
        return true;
    }

    internal static bool TryReadKeyAndTenant(HttpContext context, string projectId, out AppKey key, out string tenantId, out IResult? error)
    {
        tenantId = DatabaseAccess.RouteValue(context, "tenantId");
        return TryReadKey(context, projectId, out key, out error);
    }
}

public sealed class ListAppPinsEndpoint(RequestAuth auth, IServiceProvider services) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(AppPinHttp.ListRoute);
        AuthenticateInHandler();
        Tags(AppPinHttp.Tag);
        Summary("List tenant release pins");
        Description("Lists all tenants pinned to a release version of this app (cursor and limit pagination). Requires Viewer (or apps:read API key).");
        Produces<AppPinListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<AppPinStore>() is not { } pins)
        {
            return AppPinHttp.Disabled();
        }

        return await AppPinHttp.AuthorizeAsync(auth, HttpContext, cancellationToken).ConfigureAwait(false) switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await ListAsync(pins, granted.Project.Id, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> ListAsync(AppPinStore pins, string projectId, CancellationToken cancellationToken)
    {
        if (!AppPinHttp.TryReadKey(HttpContext, projectId, out var key, out var bad))
        {
            return bad!;
        }

        int? limit = null;
        if (HttpContext.Request.Query.TryGetValue("limit", out var rawLimit)
            && !string.IsNullOrWhiteSpace(rawLimit.ToString()))
        {
            if (!int.TryParse(rawLimit.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLimit))
            {
                return AppPinHttp.Error(AppPinError.Invalid("limit must be an integer between 1 and 200."));
            }

            limit = parsedLimit;
        }

        var cursor = HttpContext.Request.Query.TryGetValue("cursor", out var rawCursor)
            ? rawCursor.ToString()
            : null;

        return await pins.ListAsync(key, cursor, limit, cancellationToken).ConfigureAwait(false) switch
        {
            AppPinListResponse response => Results.Json(response, ServerJson.Options),
            AppPinError error => AppPinHttp.Error(error),
        };
    }
}

public sealed class GetAppPinEndpoint(RequestAuth auth, IServiceProvider services) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(AppPinHttp.Route);
        AuthenticateInHandler();
        Tags(AppPinHttp.Tag);
        Summary("Get tenant release pin");
        Description("Returns the release version pinned for the specified tenant and how many tenants are pinned on this app. Requires Admin (or apps:read/apps:deploy API key).");
        Produces<AppPinInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<AppPinStore>() is not { } pins)
        {
            return AppPinHttp.Disabled();
        }

        return await AppPinHttp.AuthorizeAsync(auth, HttpContext, cancellationToken).ConfigureAwait(false) switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => AppPinHttp.TryReadKeyAndTenant(HttpContext, granted.Project.Id, out var key, out var tenantId, out var bad)
                ? await pins.GetAsync(key, tenantId, cancellationToken).ConfigureAwait(false) switch
                {
                    AppPinInfo info => Results.Json(info, ServerJson.Options),
                    AppPinError error => AppPinHttp.Error(error),
                }
                : bad!,
        };
    }
}

public sealed class SetAppPinEndpoint(RequestAuth auth, AuditStore audit, IServiceProvider services)
    : Endpoint<SetAppPinRequest, IResult>
{
    public override void Configure()
    {
        Put(AppPinHttp.Route);
        AuthenticateInHandler();
        Tags(AppPinHttp.Tag);
        Summary("Pin tenant to app release");
        Description("Pins a tenant in this project to a specific release version of the app (max 200 pins per app). Pinned releases are preserved from cleanup. Requires Admin (or apps:deploy API key).");
        Produces<AppPinInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(SetAppPinRequest request, CancellationToken cancellationToken)
    {
        if (services.GetService<AppPinStore>() is not { } pins)
        {
            return AppPinHttp.Disabled();
        }

        return await AppPinHttp.AuthorizeAsync(auth, HttpContext, cancellationToken).ConfigureAwait(false) switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await SetAsync(pins, granted.Project.Id, request, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> SetAsync(
        AppPinStore pins,
        string projectId,
        SetAppPinRequest? request,
        CancellationToken cancellationToken)
    {
        if (!AppPinHttp.TryReadKeyAndTenant(HttpContext, projectId, out var key, out var tenantId, out var bad))
        {
            return bad!;
        }

        if (request?.Version is not { Length: > 0 } rawVersion)
        {
            return AppPinHttp.Error(AppPinError.Invalid("version is required."));
        }

        var version = rawVersion.Trim();
        var setBy = await auth.ResolveCallerAsync(HttpContext, cancellationToken).ConfigureAwait(false) switch
        {
            AuthenticatedUser user => user.Email,
            AuthenticatedApiKey apiKey => AuditActors.KeyLabel(apiKey.Name),
            UnauthorizedCaller => null,
        };
        return await pins.SetAsync(key, tenantId, version, request.Reason, setBy, cancellationToken).ConfigureAwait(false) switch
        {
            AppPinInfo info => await audit.RecordedAsync(
                HttpContext,
                Results.Json(info, ServerJson.Options),
                projectId,
                AppPinAudit.ActionSet,
                AppPinAudit.TargetType,
                $"{key.Name}:{tenantId}",
                AuditStore.Details(
                    ("app", key.Name),
                    ("tenantId", tenantId),
                    ("version", info.Version),
                    ("pinnedCount", info.PinnedCount.ToString(CultureInfo.InvariantCulture)))).ConfigureAwait(false),
            AppPinError error => AppPinHttp.Error(error),
        };
    }
}

public sealed class DeleteAppPinEndpoint(RequestAuth auth, AuditStore audit, IServiceProvider services)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete(AppPinHttp.Route);
        AuthenticateInHandler();
        Tags(AppPinHttp.Tag);
        Summary("Unpin tenant release");
        Description("Removes a tenant's release pin so traffic returns to gradual rollout or the active release. Requires Admin (or apps:deploy API key).");
        Produces<DeletedAppPinResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<AppPinStore>() is not { } pins)
        {
            return AppPinHttp.Disabled();
        }

        return await AppPinHttp.AuthorizeAsync(auth, HttpContext, cancellationToken).ConfigureAwait(false) switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await DeleteAsync(pins, granted.Project.Id, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> DeleteAsync(
        AppPinStore pins,
        string projectId,
        CancellationToken cancellationToken)
    {
        if (!AppPinHttp.TryReadKeyAndTenant(HttpContext, projectId, out var key, out var tenantId, out var bad))
        {
            return bad!;
        }

        return await pins.DeleteAsync(key, tenantId, cancellationToken).ConfigureAwait(false) switch
        {
            DeletedAppPinResponse response => await audit.RecordedAsync(
                HttpContext,
                Results.Json(response, ServerJson.Options),
                projectId,
                AppPinAudit.ActionDeleted,
                AppPinAudit.TargetType,
                $"{key.Name}:{tenantId}",
                AuditStore.Details(
                    ("app", key.Name),
                    ("tenantId", tenantId),
                    ("pinnedCount", response.PinnedCount.ToString(CultureInfo.InvariantCulture)))).ConfigureAwait(false),
            AppPinError error => AppPinHttp.Error(error),
        };
    }
}
