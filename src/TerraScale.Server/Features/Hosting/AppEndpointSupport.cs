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

    internal static IResult Error(HostingError error) =>
        RequestAuth.ErrorResult(error.Status, error.Code, error.Message);

    internal static async ValueTask<IResult> RecordReleaseAsync(
        HttpContext context,
        AuditStore audit,
        AppKey key,
        string action,
        HostedAppResult result) =>
        result switch
        {
            HostedAppInfo info => await audit.RecordedAsync(
                context,
                Results.Json(info, HostingJson.Options),
                key.ProjectId,
                action,
                AuditTargets.App,
                key.Name),
            HostingError error => Error(error),
        };
}
