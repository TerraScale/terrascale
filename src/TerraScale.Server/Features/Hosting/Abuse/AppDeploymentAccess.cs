using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Abuse;

internal static class AppDeploymentAccess
{
    internal static async ValueTask<ProjectAccessOutcome> AuthorizeAsync(
        RequestAuth auth,
        HttpContext context,
        string? appName,
        CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(context, "projectId");
        var access = await auth.AuthorizeProjectAsync(context, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => denied,
            AuthorizedProjectAccess granted => await CheckAsync(context, granted, appName, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ProjectAccessOutcome> CheckAsync(
        HttpContext context,
        AuthorizedProjectAccess granted,
        string? appName,
        CancellationToken cancellationToken)
    {
        var project = granted.Project;
        var store = context.RequestServices.GetRequiredService<AppSuspensionStore>();
        var state = string.IsNullOrWhiteSpace(appName)
            ? await store.CheckProjectAsync(project.Id, cancellationToken).ConfigureAwait(false)
            : await store.CheckAppAsync(new AppKey(project.Id, appName.Trim().ToLowerInvariant()), cancellationToken).ConfigureAwait(false);
        return state switch
        {
            AppIsSuspended => new AccessDenied(StatusCodes.Status403Forbidden,
                new ApiError(AppSuspensionErrorCodes.AppSuspended, AppSuspensionPage.PublicMessage)),
            AppSuspensionStorageError error => new AccessDenied(StatusCodes.Status503ServiceUnavailable,
                new ApiError("storage_error", error.Message)),
            AppNotSuspended => await CheckEmailAsync(context, granted, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ProjectAccessOutcome> CheckEmailAsync(
        HttpContext context,
        AuthorizedProjectAccess granted,
        CancellationToken cancellationToken)
    {
        var gate = context.RequestServices.GetRequiredService<AppEmailGate>();
        var email = await gate.CheckOwnerAsync(granted.Project.OwnerId, cancellationToken).ConfigureAwait(false);
        if (AppEmailGate.ToHostingError(email) is { } error)
        {
            return new AccessDenied(error.Status, new ApiError(error.Code, error.Message));
        }

        return granted;
    }
}
