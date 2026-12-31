using System.Buffers;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Management;

internal static class AppManagementAuditActions
{
    internal const string AppCronTriggered = "app_cron.triggered";
    internal const string AppQueueMessageRetried = "app_queue_message.retried";
    internal const string AppQueueDeadRetried = "app_queue_dead.retried";
    internal const string AppQueueDeadDeleted = "app_queue_dead.deleted";
    internal const string AppJobCancelled = "app_job.cancelled";
}

internal readonly record struct BindingUnavailable;
internal readonly union BoundDatabaseOutcome(DatabaseInfo, DatabaseCopying, BindingUnavailable);

internal static class AppManagementSupport
{
    private static readonly SearchValues<char> ExportTailChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789_");

    internal static async ValueTask<IResult> WithProjectAsync(
        HttpContext context,
        RequestAuth auth,
        Func<string, ValueTask<IResult>> action,
        CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(context, "projectId");
        var access = await auth.AuthorizeProjectAsync(context, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await action(granted.Project.Id).ConfigureAwait(false),
        };
    }

    internal static async ValueTask<IResult> WithAppAsync(
        HttpContext context,
        RequestAuth auth,
        AppReleaseStore? releases,
        Func<AppKey, AppReleaseAppRecord, ValueTask<IResult>> action,
        CancellationToken cancellationToken)
    {
        if (releases is null)
        {
            return AppEndpointSupport.Disabled();
        }

        return await WithProjectAsync(context, auth, async projectId =>
        {
            var name = DatabaseAccess.RouteValue(context, "app");
            if (!AppOrigins.IsValidName(name))
            {
                return AppEndpointSupport.Error(HostingError.Invalid(
                    "Use 1-32 lowercase letters, digits or hyphens. Start with a letter and end with a letter or digit."));
            }

            var key = new AppKey(projectId, name);
            return await releases.GetAsync(key, cancellationToken).ConfigureAwait(false) switch
            {
                AppReleaseAppRecord record => await action(key, record).ConfigureAwait(false),
                HostingError error => AppEndpointSupport.Error(error),
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    internal static HostingError MapHostFailure(HostFailure failure) => failure.Code switch
    {
        "invalid_request" => new HostingError(StatusCodes.Status400BadRequest, failure.Code, failure.Message),
        "not_found" => new HostingError(StatusCodes.Status404NotFound, failure.Code, failure.Message),
        "conflict" or "precondition_failed" => new HostingError(StatusCodes.Status409Conflict, failure.Code, failure.Message),
        "forbidden" => new HostingError(StatusCodes.Status403Forbidden, failure.Code, failure.Message),
        "limit_exceeded" or "quota_exceeded" => new HostingError(StatusCodes.Status429TooManyRequests, failure.Code, failure.Message),
        "timeout" => new HostingError(StatusCodes.Status504GatewayTimeout, failure.Code, failure.Message),
        "unavailable" or "wrong_region" => new HostingError(StatusCodes.Status503ServiceUnavailable, failure.Code, failure.Message),
        _ => new HostingError(StatusCodes.Status500InternalServerError, failure.Code, failure.Message),
    };

    internal static (AppManifest? Manifest, HostingError? Error) Unwrap(AppManifestResult result) => result switch
    {
        AppManifest manifest => (manifest, null),
        HostingError error => (null, error),
    };

    internal static async ValueTask<AppManifestResult> LoadActiveManifestAsync(
        AppReleaseAppRecord record,
        ResolveAppLimits resolveLimits,
        CancellationToken cancellationToken)
    {
        var active = record.Releases[0];
        if (active.NeedsRedeploy || active.Manifest is not { } manifestJson)
        {
            return new HostingError(
                StatusCodes.Status409Conflict,
                "needs_redeploy",
                "This app must be redeployed to the current format before using this endpoint.");
        }

        var limits = await resolveLimits(record.Key.ProjectId, cancellationToken).ConfigureAwait(false);
        return AppManifestReader.Read(manifestJson, limits);
    }

    internal static async ValueTask<BoundDatabaseOutcome> ResolveBoundDatabaseAsync(
        SystemStore system,
        ServerConfig config,
        AppKey key,
        AppManifest manifest,
        string bindingName,
        CancellationToken cancellationToken)
    {
        if (!manifest.Databases.TryGetValue(bindingName, out var dbBinding)
            || dbBinding.Tenant
            || string.IsNullOrEmpty(dbBinding.Name))
        {
            return new BindingUnavailable();
        }

        var lookup = await system.GetDatabaseByNameAsync(key.ProjectId, dbBinding.Name, cancellationToken).ConfigureAwait(false);
        return lookup switch
        {
            DatabaseInfo db when !DatabaseReadiness.IsReady(db) => new DatabaseCopying(),
            DatabaseInfo db when db.ProjectId == key.ProjectId
                && db.Name == dbBinding.Name
                && !db.IsPlatform
                && !PlatformIdentity.IsHiddenDatabase(key.ProjectId, dbBinding.Name)
                && db.Tenant is null
                && !db.Name.StartsWith(TenantIdentity.DatabasePrefix, StringComparison.Ordinal)
                && DatabaseRegions.AllowsRegion(db.Regions, config.Region) => db,
            DatabaseInfo or SystemNotFound or SystemStorageError => new BindingUnavailable(),
        };
    }

    internal static bool IsValidExportName(string? name) =>
        name is { Length: >= 1 and <= 64 }
        && name[0] is >= 'a' and <= 'z'
        && name.AsSpan(1).IndexOfAnyExcept(ExportTailChars) < 0;

    internal static IResult BadRequest(string message) =>
        RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", message);

    internal static IResult NotFound(string code, string message) =>
        RequestAuth.ErrorResult(StatusCodes.Status404NotFound, code, message);

    internal static IResult Conflict(string code, string message) =>
        RequestAuth.ErrorResult(StatusCodes.Status409Conflict, code, message);
}
