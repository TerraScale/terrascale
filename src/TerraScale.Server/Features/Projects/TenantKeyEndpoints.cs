using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects;

public sealed record IssueTenantTokenRequest(string TenantId, IReadOnlyList<string>? Scopes = null, int? TtlSeconds = null);

public sealed record TenantTokenResponse(string Token, string TenantId, IReadOnlyList<string> Scopes, DateTimeOffset ExpiresAt);

public sealed class UpdateApiKeyEndpoint(RequestAuth auth, SystemStore systemStore, AuditStore audit, FleetKeyAccess fleet, PlatformProductAccess products) : Endpoint<UpdateApiKeyRequest, IResult>
{
    public override void Configure()
    {
        Patch("/projects/{projectId}/keys/{keyId}");
        AuthenticateInHandler();
        Tags("Projects");
        Summary("Change API key access");
        Description("Changes a key's scopes, the tenants it reaches and whether it reaches project databases, without changing its secret. Narrowing takes effect on every node as the change replicates, and tenant tokens already issued by the key are held to the new limits on their next request. Requires the user session of the project owner or an admin member; API keys are rejected.");
        Produces<ApiKeyInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(UpdateApiKeyRequest request, CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccessRoute(HttpContext, "projectId");
        var keyId = DatabaseAccessRoute(HttpContext, "keyId");
        var access = await OwnerSessionAccess.AuthorizeAsync(auth, HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted when ApiKeyScopePolicy.RequestsAppUpgrade(request.Scopes)
                && await fleet.CheckAppUpgradeAsync(HttpContext) is { } blocked => blocked,
            OwnerSessionGranted => await systemStore.UpdateApiKeyAsync(projectId, keyId, request, fleet.TenantLimits, await products.HasFunctionsAsync(projectId, cancellationToken), cancellationToken) switch
            {
                ApiKeyInfo key => await UpdatedAsync(projectId, await products.ShownAsync(key, cancellationToken)),
                SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "key_not_found", nf.Message),
                SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
                KeyLimitsUnavailable unavailable => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, FleetKeyAccess.UnavailableCode, unavailable.Message),
                SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
            },
        };
    }

    private ValueTask<IResult> UpdatedAsync(string projectId, ApiKeyInfo key) =>
        audit.RecordedAsync(
            HttpContext,
            Results.Json(key, ServerJson.Options),
            projectId,
            AuditActions.ApiKeyUpdated,
            AuditTargets.ApiKey,
            key.Id,
            AuditStore.Details(
                ("scopes", string.Join(',', key.Scopes ?? [])),
                ("tenants", key.Tenants?.Mode ?? string.Empty),
                ("projectDatabases", key.ProjectDatabases ? "true" : "false")));

    internal static string DatabaseAccessRoute(HttpContext context, string name) =>
        context.Request.RouteValues[name]?.ToString() ?? string.Empty;
}

public sealed class ListKeyTenantReachEndpoint(RequestAuth auth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/keys/{keyId}/tenants");
        AuthenticateInHandler();
        Tags("Projects");
        Summary("List tenants a key reached");
        Description("Lists the tenants whose databases this key, or a tenant token it issued, reached, newest first, with when each was first and last reached. Times are accurate to five minutes and rows are kept for 90 days after the last access. Requires the user session of the project owner or an admin member.");
        Produces<KeyTenantReachResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = UpdateApiKeyEndpoint.DatabaseAccessRoute(HttpContext, "projectId");
        var keyId = UpdateApiKeyEndpoint.DatabaseAccessRoute(HttpContext, "keyId");
        var access = await OwnerSessionAccess.AuthorizeAsync(auth, HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted => await systemStore.ListTenantReachAsync(projectId, keyId, cancellationToken) switch
            {
                KeyTenantReachResponse page => Results.Json(page, ServerJson.Options),
                SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
            },
        };
    }
}

public sealed class IssueTenantTokenEndpoint(RequestAuth auth, SystemStore systemStore, TenantCatalog catalog) : Endpoint<IssueTenantTokenRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/tenant-tokens");
        AuthenticateInHandler();
        Tags("Tenancy");
        Summary("Issue a tenant token");
        Description("Issues a short-lived token that reaches only one tenant's databases, with at most the calling key's db:read, db:write, db:admin and live:subscribe scopes, for 30 to 3600 seconds (default 900). SDKs can mint the same token locally from the key secret without this call. The token stops working when its key is revoked, rotated, expires or no longer reaches the tenant. Requires an API key that reaches the tenant.");
        Produces<TenantTokenResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(IssueTenantTokenRequest request, CancellationToken cancellationToken)
    {
        var projectId = UpdateApiKeyEndpoint.DatabaseAccessRoute(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        if (access is AccessDenied denied)
        {
            return TenancyHttp.Denied(denied);
        }

        if (await auth.ResolveCallerAsync(HttpContext, cancellationToken) is not AuthenticatedApiKey key)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "api_key_required", "Tenant tokens are issued from an API key.");
        }

        if (request.TenantId is not { } tenantId || !ApiKeyTenantAccess.IsTenantId(tenantId))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "tenantId must be a tenant id.");
        }

        await systemStore.EnsureTokenSignerAsync(key.KeyId, cancellationToken);
        return await catalog.GetTenantAsync(key.ProjectId, tenantId, cancellationToken) switch
        {
            TenantInfo tenant => systemStore.IssueTenantToken(key, tenant, request.Scopes, request.TtlSeconds) switch
            {
                IssuedTenantToken issued => Results.Json(new TenantTokenResponse(issued.Token, tenant.Id, issued.Scopes, issued.ExpiresAt), ServerJson.Options),
                TenantTokenRefused refused => RequestAuth.ErrorResult(refused.StatusCode, refused.Code, refused.Message),
            },
            SystemNotFound => TenancyHttp.HiddenTenant(tenantId),
            SystemStorageError error => TenancyHttp.Storage(error),
        };
    }
}

public sealed record CurrentKeyResponse(
    string KeyId,
    string ProjectId,
    string Name,
    IReadOnlyList<string> Scopes,
    ApiKeyTenantsInfo Tenants,
    bool ProjectDatabases,
    bool TenantTokens,
    string? TenantId,
    DateTimeOffset? ExpiresAt);

public sealed class CurrentKeyEndpoint(RequestAuth auth, SystemStore systemStore, PlatformProductAccess products) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/auth/key");
        AuthenticateInHandler();
        Tags("Projects");
        Summary("Describe the calling key");
        Description("Returns the calling API key's id, project, scopes and tenant access, or for a tenant token its tenant and expiry, so an SDK given only a key secret can mint tenant tokens locally. Never returns a secret.");
        Produces<CurrentKeyResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        switch (caller)
        {
            case AuthenticatedApiKey key:
                await systemStore.EnsureTokenSignerAsync(key.KeyId, cancellationToken);
                return Results.Json(
                    new CurrentKeyResponse(
                        key.KeyId,
                        key.ProjectId,
                        key.Name,
                        await products.ShownScopesAsync(key, cancellationToken),
                        key.VisibleTenantAccess.ToInfo(),
                        key.ReachesProjectDatabases,
                        !key.IsTenantToken && systemStore.CanIssueTenantTokens(key.KeyId),
                        key.TokenTenantId,
                        key.TokenExpiresAt),
                    ServerJson.Options);
            case AuthenticatedUser:
                return RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "api_key_required", "Send an API key or tenant token.");
            case UnauthorizedCaller denied:
                return RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, denied.Code, denied.Reason);
        }

        throw new System.Diagnostics.UnreachableException();
    }
}
