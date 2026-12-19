using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Audit;

public static class AuditLogQueries
{
    public const string Tag = "Audit";

    public static async ValueTask<IResult> HandleAsync(
        RequestAuth auth,
        AuditStore store,
        HttpContext context,
        string projectId,
        AuditLogQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentNullException.ThrowIfNull(context);
        var access = await auth.AuthorizeProjectAsync(context, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await ListAsync(auth, store, context, granted.Project, query, cancellationToken),
        };
    }

    private static async ValueTask<IResult> ListAsync(
        RequestAuth auth,
        AuditStore store,
        HttpContext context,
        ProjectInfo project,
        AuditLogQuery query,
        CancellationToken cancellationToken)
    {
        var includeIp = await CanSeeIpAddressesAsync(auth, context, project, cancellationToken);
        var page = await store.ListAsync(project.Id, query, includeIp, cancellationToken);
        return page switch
        {
            ItemPage<AuditLogEntry> items => Results.Json(new AuditLogListResponse(items.Items, items.NextCursor), ServerJson.Options),
            AuditQueryInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private static async ValueTask<bool> CanSeeIpAddressesAsync(RequestAuth auth, HttpContext context, ProjectInfo project, CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(context, cancellationToken);
        return caller switch
        {
            AuthenticatedUser => ProjectRoles.Parse(project.Role) >= ProjectRole.Admin,
            AuthenticatedApiKey key => key.Scopes.HasFlag(ApiKeyScopes.AuditRead),
            UnauthorizedCaller => false,
        };
    }
}
