using TerraScale.Endpoints;
using TerraScale.Engine.Replication;
using TerraScale.Hosting;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

internal static class AppEndpointSupport
{
    internal static IResult Disabled() =>
        RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "hosting_disabled", "App hosting is disabled.");

    internal static IResult Denied(AccessDenied denied) =>
        RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message);

    internal static IResult Error(HostingError error) => new AppError(error);

    private sealed class AppError(HostingError error) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            if (!httpContext.Response.Headers.ContainsKey(RequestIdentity.Header))
            {
                httpContext.Response.Headers[RequestIdentity.Header] = httpContext.TraceIdentifier;
            }
            if (error.RoutingHint is { } placement)
            {
                httpContext.RequestServices.GetRequiredService<AppRegions>().ApplyHeaders(httpContext.Response, placement);
            }
            return RequestAuth.ErrorResult(error.Status, error.Code, error.Message).ExecuteAsync(httpContext);
        }
    }

    internal static async ValueTask<IResult> ApplyAsync(
        HttpContext context, AppService apps, AuditStore audit, AppMutation command, CancellationToken ct)
    {
        if (command.Validate() is { } invalid)
        {
            return Error(invalid);
        }
        var coordinator = context.RequestServices.GetRequiredService<ReplicationCoordinator>();
        var transport = context.RequestServices.GetRequiredService<AppPeerTransport>();
        var regions = context.RequestServices.GetRequiredService<AppRegions>();
        var inbound = ReadBookmark(context.Request);
        var slot = coordinator.BeginCommitScope();
        var outcome = await transport.ManageAsync(apps, command, inbound, ct);
        var bookmark = outcome.Bookmark
            ?? (outcome.DatabaseKey is { Length: > 0 } dbKey ? slot.Resolve(dbKey) : null)
            ?? slot.Resolve(SystemStore.SystemDb);

        return outcome.Result switch
        {
            HostedAppInfo info => await RecordedAsync(
                command.Deploy is not null ? AuditActions.AppDeployed : AuditActions.AppRolledBack, info, info.Releases[0].Placement),
            DeletedAppResponse deleted => await RecordedAsync(AuditActions.AppDeleted, deleted, outcome.Placement),
            InvokeAppResponse invoked => await RecordedAsync(AuditActions.AppInvoked, invoked, outcome.Placement),
            HostingError { Code: AppPeerTransport.Refreshing } applied =>
                await audit.RecordedAsync(context, Error(applied), command.Key.ProjectId,
                    command.Delete ? AuditActions.AppDeleted : command.Deploy is not null ? AuditActions.AppDeployed : AuditActions.AppRolledBack,
                    AuditTargets.App, command.Key.Name),
            HostingError error => Error(error),
        };

        async ValueTask<IResult> RecordedAsync<T>(string action, T value, AppPlacement? placement)
        {
            var recorded = await audit.RecordedAsync(context, Results.Json(value, HostingJson.Options), command.Key.ProjectId,
                action, AuditTargets.App, command.Key.Name);
            regions.ApplyHeaders(context.Response, placement);
            var finalBookmark = bookmark ?? slot.Resolve(SystemStore.SystemDb);
            if (finalBookmark is { } written)
            {
                context.Response.Headers[ReplicationBookmarkMiddleware.BookmarkHeader] = written.Format();
            }
            return recorded;
        }
    }

    private static CausalBookmark? ReadBookmark(HttpRequest request)
    {
        if (!request.Headers.TryGetValue(ReplicationBookmarkMiddleware.BookmarkHeader, out var values) || values.Count == 0)
        {
            return null;
        }
        var raw = values.Count == 1 ? values[0] : values.ToString();
        return CausalBookmark.TryParse(raw, out var bookmark) ? bookmark : null;
    }
}
