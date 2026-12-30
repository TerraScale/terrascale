using System.Collections.Frozen;

namespace TerraScale.Server.Infrastructure;

public sealed partial class RequestAuth
{
    private const string DatabaseRoute = "/databases/{database}";

    private static readonly FrozenSet<(string Method, string Route)> TenantTokenBlockedRoutes = new[]
    {
        ("DELETE", DatabaseRoute),
        ("PATCH", DatabaseRoute),
        ("POST", DatabaseRoute + "/evict"),
        ("POST", DatabaseRoute + "/hydrate"),
    }.ToFrozenSet();

    private static readonly FrozenSet<(string Method, string Route)> PerTenantLifecycleRoutes = new[]
    {
        ("GET", "/tenants"),
        ("POST", "/tenants"),
        ("GET", "/tenants/{tenantId}"),
        ("POST", "/tenants/{tenantId}/databases"),
        ("POST", "/tenant-tokens"),
    }.ToFrozenSet();

    private static readonly FrozenSet<(string Method, string Route)> ProjectDatabaseRoutes = new[]
    {
        ("GET", "/databases"),
        ("POST", "/databases"),
        ("GET", "/events"),
    }.ToFrozenSet();

    public static AccessDenied TenantTokenOutOfScope(string? requestId = null) =>
        new(
            StatusCodes.Status403Forbidden,
            new ApiError("tenant_token_scope", "A tenant token can only read and write the databases of its own tenant.", requestId));

    public static AccessDenied TenantAccessLimited(string? requestId = null) =>
        new(
            StatusCodes.Status403Forbidden,
            new ApiError("tenant_access_limited", "This API key reaches only some tenants, so it cannot change settings that affect every tenant.", requestId));

    public static AccessDenied TenantListLimited(string? requestId = null) =>
        new(
            StatusCodes.Status403Forbidden,
            new ApiError("tenant_access_limited", "This API key reaches only some tenants, so it cannot list every tenant. Ask for one tenantId.", requestId));

    public static AccessDenied ProjectDatabasesDenied(string? requestId = null) =>
        new(
            StatusCodes.Status403Forbidden,
            new ApiError("project_databases_denied", "This API key reaches only tenant databases.", requestId));

    private static AccessDenied? KeyRouteDenial(HttpContext context, ProjectAccessRule rule, AuthenticatedApiKey key, string? requestId)
    {
        var route = (rule.Method, rule.Route);
        if (key.IsTenantToken)
        {
            var tenantRoute = rule.Route.StartsWith(DatabaseRoute, StringComparison.Ordinal)
                && !rule.Route.StartsWith(DatabaseRoute + "/backups", StringComparison.Ordinal)
                && !TenantTokenBlockedRoutes.Contains(route);
            return tenantRoute || route == ("GET", "/database-directory") ? null : TenantTokenOutOfScope(requestId);
        }

        if (!key.TenantAccess.IsAll
            && (rule.KeyScope & ApiKeyScopes.TenancyManage) == ApiKeyScopes.TenancyManage
            && (key.Scopes & ApiKeyScopes.TenancyManage) == ApiKeyScopes.TenancyManage
            && !PerTenantLifecycleRoutes.Contains(route))
        {
            return TenantAccessLimited(requestId);
        }

        if (!key.ProjectDatabases && ProjectDatabaseRoutes.Contains(route))
        {
            return ProjectDatabasesDenied(requestId);
        }

        return null;
    }
}
