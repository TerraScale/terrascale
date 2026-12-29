using TerraScale.Functions.Hosting;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.Api;

public sealed record FunctionsDenied(IResult Result, bool Transient = false);

public readonly union FunctionsAccessOutcome(FunctionCaller, FunctionsDenied);

public sealed class FunctionsAccess(FunctionsSettings settings, FunctionsKillSwitch killSwitch, RequestAuth auth, FeatureGateStore features, BillingStore billing, PeerAuth peerAuth, ReplicationCoordinator coordinator)
{
    public bool Enabled => settings.Enabled;

    public static IResult NotFound() => RequestAuth.UnknownRouteResult();

    public async ValueTask<bool> StillAllowedAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        RequestAuth.InvalidateCallerCache(context);
        var outcome = await AuthorizeAsync(context, cancellationToken);
        RequestAuth.ClearAuthorizedProject(context);
        return outcome switch
        {
            FunctionCaller => true,
            FunctionsDenied denied => denied.Transient,
        };
    }

    public async ValueTask<bool> CatchUpWithSenderAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!settings.Enabled
            || !DatabaseRegionProxyMiddleware.HasHopHeader(context.Request)
            || peerAuth.Verify(context) is not PeerAuthorized
            || context.Request.Headers[PeerAuth.NodeHeaderName].ToString() is not { Length: > 0 } sender
            || !await coordinator.PullSystemFromPeerAsync(sender, cancellationToken))
        {
            return false;
        }

        RequestAuth.InvalidateCallerCache(context);
        return true;
    }

    public async ValueTask<FunctionsAccessOutcome> AuthorizeAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!settings.Enabled)
        {
            return new FunctionsDenied(NotFound());
        }

        if (killSwitch.IsActive())
        {
            return new FunctionsDenied(new FunctionProblem(StatusCodes.Status503ServiceUnavailable, "functions_unavailable", "Functions are temporarily stopped on this server.", TimeSpan.FromSeconds(30)).ToResult(), true);
        }

        var projectId = DatabaseAccess.RouteValue(context, "projectId");
        var access = await auth.AuthorizeProjectAsync(context, projectId, cancellationToken);
        if (access is not AuthorizedProjectAccess granted)
        {
            return access switch
            {
                AccessDenied denied => new FunctionsDenied(RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message), Realtime.RealtimeEndpointSupport.StillAuthorized(denied)),
                AuthorizedProjectAccess => new FunctionsDenied(NotFound()),
            };
        }

        var project = granted.Project;
        switch (await PlatformFeatures.CheckAsync(features, PlatformFeatures.Functions, project.OwnerId, cancellationToken))
        {
            case PlatformFeatureEnabled:
                break;
            case PlatformFeatureDisabled:
                return new FunctionsDenied(NotFound());
            case SystemStorageError:
                return new FunctionsDenied(RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "feature_unavailable", "Feature availability could not be checked."), true);
        }

        var plan = await billing.CheckMonthlyRequestQuotaAsync(project.OwnerId, project.Id, cancellationToken) switch
        {
            QuotaAvailable available => available.PlanSlug,
            PlanLimitExceeded exceeded => exceeded.PlanSlug,
            BillingStorageError => null,
        };
        if (plan is null)
        {
            return new FunctionsDenied(new FunctionProblem(StatusCodes.Status503ServiceUnavailable, "quota_unavailable", "The project's plan could not be read right now.", TimeSpan.FromSeconds(5)).ToResult(), true);
        }

        return await auth.ResolveCallerAsync(context, cancellationToken) switch
        {
            AuthenticatedUser user => new FunctionCaller(project.Id, project.OwnerId, new CreatorRecord("user", user.UserId, user.Name is { Length: > 0 } name ? name : "Signed-in user"), null, project.Role, plan, true),
            AuthenticatedApiKey key => new FunctionCaller(project.Id, project.OwnerId, new CreatorRecord("key", key.KeyId, key.Name), key.Scopes, null, plan, key.ReachesProjectDatabases),
            UnauthorizedCaller => new FunctionsDenied(RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", "Sign in or use an API key.")),
        };
    }
}
