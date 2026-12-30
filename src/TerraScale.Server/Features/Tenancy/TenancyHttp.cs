using System.Globalization;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

internal static class TenancyHttp
{
    private const int MaxNamesInMessage = 10;

    internal static string ProjectId(HttpContext context) => DatabaseAccess.RouteValue(context, "projectId");

    internal static string TenantId(HttpContext context) => DatabaseAccess.RouteValue(context, "tenantId");

    internal static IResult Ok<T>(T value) => Results.Json(value, ServerJson.Options);

    internal static async ValueTask<ApiKeyTenantAccess?> LimitedAccessAsync(RequestAuth auth, HttpContext context, CancellationToken cancellationToken) =>
        await auth.ResolveCallerAsync(context, cancellationToken) is AuthenticatedApiKey { TenantAccess: { IsAll: false } limited } ? limited : null;

    internal static IResult OutsideKeyTenants() =>
        RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "tenant_access_limited", "This API key cannot reach tenants of this type or external ID.");

    internal static IResult DeleteNeedsAllTenants() =>
        RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "tenant_access_limited", "Deleting a tenant needs an API key that reaches all tenants, or a project admin session.");

    internal static IResult HasDatabases(TenantDatabaseNames remaining) =>
        new ApiErrorResult(StatusCodes.Status409Conflict, "tenant_has_databases", HasDatabasesMessage(remaining), databases: remaining.Names);

    private static string HasDatabasesMessage(TenantDatabaseNames remaining)
    {
        var count = remaining.Total.ToString(CultureInfo.InvariantCulture);
        var named = Math.Min(remaining.Names.Count, MaxNamesInMessage);
        var more = remaining.Total > named ? $" and {(remaining.Total - named).ToString(CultureInfo.InvariantCulture)} more" : string.Empty;
        return $"This tenant still has {count} {(remaining.Total == 1 ? "database" : "databases")}: {string.Join(", ", remaining.Names.Take(named))}{more}. Nothing was deleted. Delete the databases first, then the tenant.";
    }

    internal static IResult HiddenTenant(string tenantId) =>
        RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "tenant_not_found", $"Tenant '{tenantId}' not found.");

    internal static IResult Denied(AccessDenied denied) =>
        RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message);

    internal static IResult? PlatformProtected(ProjectInfo project) =>
        PlatformIdentity.IsPlatformProject(project.Id)
            ? RequestAuth.ErrorResult(
                StatusCodes.Status409Conflict,
                "platform_record_protected",
                "Tenancy for the internal platform project is managed by the server.")
            : null;

    internal static IResult Invalid(SystemValidation invalid) =>
        RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message);

    internal static IResult NotFound(SystemNotFound notFound) =>
        RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "tenant_not_found", notFound.Message);

    internal static IResult Conflict(SystemConflict conflict) =>
        RequestAuth.ErrorResult(StatusCodes.Status409Conflict, conflict.Code, conflict.Message);

    internal static IResult NotEnabled(TenancyNotEnabled notEnabled) =>
        RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "tenancy_disabled", notEnabled.Message);

    internal static IResult FeatureDisabled() => PlatformFeatures.Disabled();

    internal static IResult LimitExceeded(PlanLimitExceeded exceeded) => PlanQuotaHttp.Exceeded(exceeded);

    internal static IResult Storage(SystemStorageError error) => RequestAuth.StorageErrorResult(error.Message);

    internal static IResult AuthorityUnavailable(TenancyAuthorityUnavailable unavailable) =>
        new RetryLaterResult(
            RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, unavailable.Code, unavailable.Message),
            unavailable.Retryable ? TenantAuthority.RetryAfter : null);

    private sealed class RetryLaterResult(IResult inner, TimeSpan? retryAfter) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);
            httpContext.Response.Headers.CacheControl = "private, no-store";
            if (retryAfter is { } delay)
            {
                httpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(delay.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            }

            return inner.ExecuteAsync(httpContext);
        }
    }
}
