using TerraScale.Hosting;
using TerraScale.Server.Features.Projects.Audit;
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
        if (!command.Valid)
        {
            return Error(HostingError.Invalid("Choose a valid application and operation."));
        }
        var transport = context.RequestServices.GetRequiredService<AppPeerTransport>();
        return await transport.ManageAsync(apps, command, ct) switch
        {
            HostedAppInfo info => await RecordedAsync(
                command.Deploy is not null ? AuditActions.AppDeployed : AuditActions.AppRolledBack, info),
            DeletedAppResponse deleted => await RecordedAsync(AuditActions.AppDeleted, deleted),
            InvokeAppResponse invoked => await RecordedAsync(AuditActions.AppInvoked, invoked),
            HostingError error => Error(error),
        };

        async ValueTask<IResult> RecordedAsync<T>(string action, T value) =>
            await audit.RecordedAsync(context, Results.Json(value, HostingJson.Options), command.Key.ProjectId,
                action, AuditTargets.App, command.Key.Name);
    }
}
