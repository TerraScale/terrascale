using TerraScale.Server.Features.Files;
using TerraScale.Server.Features.Projects.Members;

namespace TerraScale.Server.Infrastructure;

public sealed partial class RequestAuth
{
    public ValueTask<ProjectAccessOutcome> AuthorizeFilesAsync(
        HttpContext context,
        string projectId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return FileScope.TenantId(context) is { } tenantId
            ? AuthorizeTenantFilesAsync(context, projectId, tenantId, cancellationToken)
            : AuthorizeProjectAsync(context, projectId, cancellationToken);
    }

    private async ValueTask<ProjectAccessOutcome> AuthorizeTenantFilesAsync(
        HttpContext context,
        string projectId,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var access = await DecideProjectAccessAsync(context, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => denied,
            AuthorizedProjectAccess granted => await ConfirmFilesReachAsync(context, granted, tenantId, cancellationToken),
        };
    }

    private async ValueTask<ProjectAccessOutcome> ConfirmFilesReachAsync(
        HttpContext context,
        AuthorizedProjectAccess granted,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var project = granted.Project;
        var requestId = context.TraceIdentifier;
        var hidden = new AccessDenied(StatusCodes.Status404NotFound, new ApiError("tenant_not_found", $"Tenant '{tenantId}' not found.", requestId));
        var caller = await ResolveCallerAsync(context, cancellationToken);
        var admitted = caller switch
        {
            AuthenticatedUser user => user.UserId == project.OwnerId || (!project.IsPlatform && ProjectRoles.Parse(project.Role) >= ProjectRole.Admin),
            AuthenticatedApiKey apiKey => !project.IsPlatform && !apiKey.IsTenantToken && apiKey.ProjectId == project.Id,
            UnauthorizedCaller => false,
        };
        if (!admitted)
        {
            return hidden;
        }

        AuthenticatedApiKey? callerKey = null;
        if (caller is AuthenticatedApiKey key)
        {
            if (FileLinks.Applied(context) is { } claims)
            {
                await systemStore.EnsureTokenSignerAsync(claims.KeyId, cancellationToken);
                if (authCache.FindTokenSigner(claims.KeyId) is not { Active: true } signer
                    || signer.Key.ProjectId != project.Id || signer.Key.KeyId != key.KeyId
                    || (signer.Key.Scopes & key.Scopes) != key.Scopes)
                {
                    return hidden;
                }

                key = key with { Tenants = signer.Key.Identity.TenantAccess };
            }

            if (!key.TenantAccess.MayMatchTenantId(tenantId))
            {
                return hidden;
            }

            callerKey = key;
        }

        var lookup = await systemStore.GetTenantAsync(project.Id, tenantId, cancellationToken);
        return lookup switch
        {
            TenantInfo tenant when tenant.ProjectId == project.Id && tenant.Id == tenantId && (callerKey is not { } apiKey || apiKey.Reaches(tenant)) =>
                GrantTenantFiles(context, granted, tenant, callerKey),
            SystemNotFound when (callerKey is null || callerKey.Value.TenantAccess.IsAll)
                && HttpMethods.IsDelete(context.Request.Method)
                && ProjectAccessPolicy.For(context).Route == "/tenants/{tenantId}/buckets/{bucket}"
                && tenantId.Length == 32 && tenantId.All(static c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f') => Stamp(context, granted),
            TenantInfo or SystemNotFound => hidden,
            SystemStorageError error => new AccessDenied(StatusCodes.Status500InternalServerError, new ApiError("storage_error", SanitizeStorageDetail(error.Message), requestId)),
        };
    }

    private AuthorizedProjectAccess GrantTenantFiles(HttpContext context, AuthorizedProjectAccess granted, TenantInfo tenant, AuthenticatedApiKey? key)
    {
        if (key is { } reached)
        {
            systemStore.RecordTenantReach(reached, tenant);
        }

        return Stamp(context, granted);
    }
}
