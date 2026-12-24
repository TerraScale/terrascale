using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class DatabaseRouteAccess(RequestAuth auth, EdgeReadToken edgeReadToken)
{
    private const string EdgeTokenPrefix = EdgeReadToken.Version + ".";

    public async ValueTask<AccessDenied?> DenialAsync(
        HttpContext context,
        string projectId,
        string databaseName,
        DatabaseInfo? db,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var tenantBound = db?.Tenant is not null;
        if (edgeReadToken.IsConfigured && ParsedDatabaseRouteFeature.IsEligibleEdgeRead(context))
        {
            if (context.Request.Headers.TryGetValue(ReadCacheHeaders.EdgeAuthHeader, out var edgeAuthValues)
                && edgeAuthValues.Count > 0)
            {
                if (edgeAuthValues.Count != 1)
                {
                    return new AccessDenied(StatusCodes.Status401Unauthorized, new ApiError("malformed_edge_auth", "Edge auth header is malformed."));
                }

                return edgeReadToken.VerifyEdgeAuth(edgeAuthValues[0], projectId, EdgeReadToken.RawRequestPath(context)) switch
                {
                    EdgeAuthVerified when tenantBound => RequestAuth.TenantDatabaseHidden(databaseName),
                    EdgeAuthVerified => null,
                    EdgeAuthInvalid invalid => new AccessDenied(StatusCodes.Status401Unauthorized, new ApiError(invalid.Code, invalid.Reason)),
                };
            }

            if (RequestAuth.TryExtractBearerTokenWithPrefix(context, EdgeTokenPrefix, out var bearer))
            {
                return edgeReadToken.VerifyToken(bearer, projectId, EdgeReadToken.ReadScope) switch
                {
                    EdgeReadTokenClaims when tenantBound => RequestAuth.TenantDatabaseHidden(databaseName),
                    EdgeReadTokenClaims => null,
                    EdgeReadTokenInvalid invalid => new AccessDenied(
                        invalid.Code is "project_mismatch" or "insufficient_scope"
                            ? StatusCodes.Status403Forbidden
                            : StatusCodes.Status401Unauthorized,
                        new ApiError(invalid.Code, invalid.Reason)),
                };
            }
        }

        var access = await auth.DecideProjectAccessAsync(context, projectId, cancellationToken);
        return access switch
        {
            AuthorizedProjectAccess granted when db?.Tenant is not null => await TenantDenialAsync(context, granted.Project, db, cancellationToken),
            AuthorizedProjectAccess => await auth.ProjectDatabaseDenialAsync(context, databaseName, cancellationToken),
            AccessDenied denied => denied,
        };
    }

    private async ValueTask<AccessDenied?> TenantDenialAsync(
        HttpContext context,
        ProjectInfo project,
        DatabaseInfo db,
        CancellationToken cancellationToken)
    {
        var tenant = await auth.AuthorizeTenantDatabaseAsync(context, project, db, cancellationToken);
        return tenant switch
        {
            TenantAccessGranted => null,
            AccessDenied denied => denied,
        };
    }
}
