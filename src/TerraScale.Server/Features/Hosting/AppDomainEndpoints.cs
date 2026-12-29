using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

internal static class AppDomainHttp
{
    internal const string Route = "/projects/{projectId}/app-domains";
    internal const string Tag = "App domains";
    internal const string Access = "Requires the project owner's signed-in session; API keys are not accepted.";
    internal const string ActionUpdated = "app_domain.updated";
    private const int VerificationsPerMinute = 20;

    internal static IResult Disabled() =>
        RequestAuth.ErrorResult(
            StatusCodes.Status503ServiceUnavailable,
            "app_domains_disabled",
            "Custom app domains are not enabled on this server.");

    internal static IResult Error(AppDomainError error) => RequestAuth.ErrorResult(error.Status, error.Code, error.Message);

    internal static IResult Info(AppDomainInfo info, int status = StatusCodes.Status200OK) =>
        Results.Json(info, ServerJson.Options, statusCode: status);

    internal static async ValueTask<ProjectAccessOutcome> AuthorizeAsync(RequestAuth auth, HttpContext context, CancellationToken cancellationToken) =>
        await auth.AuthorizeProjectAsync(context, DatabaseAccess.RouteValue(context, "projectId"), cancellationToken);

    internal static IResult? Throttle(LocalRateLimiter limiter, HttpContext context, string projectId)
    {
        if (limiter.Acquire("app-domain-verify:" + projectId, VerificationsPerMinute) is not RateLimitExceeded exceeded)
        {
            return null;
        }
        context.Response.Headers.RetryAfter = Math.Ceiling(exceeded.RetryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        return RequestAuth.ErrorResult(StatusCodes.Status429TooManyRequests, "rate_limited", "Too many verification attempts. Try again shortly.");
    }

    internal static Dictionary<string, string> Details(AppDomainInfo info) =>
        info.TenantId is { Length: > 0 } tenantId
            ? AuditStore.Details(("host", info.Host), ("path", info.Path), ("app", info.App), ("status", info.Status), ("tenantId", tenantId))
            : AuditStore.Details(("host", info.Host), ("path", info.Path), ("app", info.App), ("status", info.Status));
}

public sealed class ListAppDomainsEndpoint(RequestAuth auth, IServiceProvider services) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(AppDomainHttp.Route);
        AuthenticateInHandler();
        Tags(AppDomainHttp.Tag);
        Summary("List app domains");
        Description("Lists the project's custom hosts and mount paths, their DNS verification records and their HTTPS readiness. " + AppDomainHttp.Access);
        Produces<AppDomainList>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<AppDomainService>() is not { } domains)
        {
            return AppDomainHttp.Disabled();
        }
        return await AppDomainHttp.AuthorizeAsync(auth, HttpContext, cancellationToken) switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await domains.ListAsync(granted.Project.Id, cancellationToken) switch
            {
                AppDomainList list => Results.Json(list, ServerJson.Options),
                AppDomainError error => AppDomainHttp.Error(error),
            },
        };
    }
}

public sealed class CreateAppDomainEndpoint(RequestAuth auth, AuditStore audit, IServiceProvider services)
    : Endpoint<CreateAppDomainRequest, IResult>
{
    public override void Configure()
    {
        Post(AppDomainHttp.Route);
        AuthenticateInHandler();
        Tags(AppDomainHttp.Tag);
        Summary("Add app domain");
        Description("Adds a host and mount path that routes to one of the project's hosted apps after DNS ownership verification. The response lists the exact TXT record to publish. " + AppDomainHttp.Access);
        Produces<AppDomainInfo>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CreateAppDomainRequest request, CancellationToken cancellationToken)
    {
        if (services.GetService<AppDomainService>() is not { } domains)
        {
            return AppDomainHttp.Disabled();
        }
        return await Abuse.AppDeploymentAccess.AuthorizeAsync(auth, HttpContext, request.App, cancellationToken) switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await domains.CreateAsync(granted.Project.Id, request, cancellationToken) switch
            {
                AppDomainInfo info => await audit.RecordedAsync(HttpContext, AppDomainHttp.Info(info, StatusCodes.Status201Created),
                    granted.Project.Id, AuditActions.AppDomainCreated, AuditTargets.AppDomain, info.Id, AppDomainHttp.Details(info)),
                AppDomainError error => AppDomainHttp.Error(error),
            },
        };
    }
}

public sealed class VerifyAppDomainEndpoint(RequestAuth auth, AuditStore audit, LocalRateLimiter limiter, IServiceProvider services)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post(AppDomainHttp.Route + "/{id}/verify");
        AuthenticateInHandler();
        Tags(AppDomainHttp.Tag);
        Summary("Verify app domain");
        Description("Looks up the host's TXT verification record on public DNS resolvers and, when every resolver returns it, assigns the host to this project. Verification does not mean HTTPS is ready; check the https field. " + AppDomainHttp.Access);
        Produces<AppDomainInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<AppDomainService>() is not { } domains)
        {
            return AppDomainHttp.Disabled();
        }
        return await AppDomainHttp.AuthorizeAsync(auth, HttpContext, cancellationToken) switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => AppDomainHttp.Throttle(limiter, HttpContext, granted.Project.Id)
                ?? await VerifyAsync(domains, granted.Project.Id, cancellationToken),
        };
    }

    private async ValueTask<IResult> VerifyAsync(AppDomainService domains, string projectId, CancellationToken cancellationToken) =>
        await domains.VerifyAsync(projectId, DatabaseAccess.RouteValue(HttpContext, "id"), cancellationToken) switch
        {
            AppDomainInfo info => await audit.RecordedAsync(HttpContext, AppDomainHttp.Info(info),
                projectId, AuditActions.AppDomainVerified, AuditTargets.AppDomain, info.Id, AppDomainHttp.Details(info)),
            AppDomainError error => AppDomainHttp.Error(error),
        };
}

public sealed class UpdateAppDomainEndpoint(RequestAuth auth, AuditStore audit, IServiceProvider services)
    : Endpoint<UpdateAppDomainRequest, IResult>
{
    public override void Configure()
    {
        Patch(AppDomainHttp.Route + "/{id}");
        AuthenticateInHandler();
        Tags(AppDomainHttp.Tag);
        Summary("Update app domain");
        Description("Links a custom domain route to a tenant in this project, or unlinks it when tenantId is null. " + AppDomainHttp.Access);
        Produces<AppDomainInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(UpdateAppDomainRequest request, CancellationToken cancellationToken)
    {
        if (services.GetService<AppDomainService>() is not { } domains)
        {
            return AppDomainHttp.Disabled();
        }
        return await AppDomainHttp.AuthorizeAsync(auth, HttpContext, cancellationToken) switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await domains.UpdateAsync(
                granted.Project.Id,
                DatabaseAccess.RouteValue(HttpContext, "id"),
                request,
                cancellationToken) switch
            {
                AppDomainInfo info => await audit.RecordedAsync(HttpContext, AppDomainHttp.Info(info),
                    granted.Project.Id, AppDomainHttp.ActionUpdated, AuditTargets.AppDomain, info.Id, AppDomainHttp.Details(info)),
                AppDomainError error => AppDomainHttp.Error(error),
            },
        };
    }
}

public sealed class DeleteAppDomainEndpoint(RequestAuth auth, AuditStore audit, IServiceProvider services)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete(AppDomainHttp.Route + "/{id}");
        AuthenticateInHandler();
        Tags(AppDomainHttp.Tag);
        Summary("Delete app domain");
        Description("Stops routing the host and path. When it was the project's last path on the host, the project's ownership of the host is released. " + AppDomainHttp.Access);
        Produces<DeletedAppDomainResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<AppDomainService>() is not { } domains)
        {
            return AppDomainHttp.Disabled();
        }
        return await AppDomainHttp.AuthorizeAsync(auth, HttpContext, cancellationToken) switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await DeleteAsync(domains, granted.Project.Id, cancellationToken),
        };
    }

    private async ValueTask<IResult> DeleteAsync(AppDomainService domains, string projectId, CancellationToken cancellationToken)
    {
        var id = DatabaseAccess.RouteValue(HttpContext, "id");
        return await domains.DeleteAsync(projectId, id, cancellationToken) switch
        {
            AppDomainDone => await audit.RecordedAsync(HttpContext, Results.Json(new DeletedAppDomainResponse(id), ServerJson.Options),
                projectId, AuditActions.AppDomainDeleted, AuditTargets.AppDomain, id),
            AppDomainError error => AppDomainHttp.Error(error),
        };
    }
}
