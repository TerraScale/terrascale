using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects;

public sealed class ListProjectsEndpoint(RequestAuth auth, SystemStore systemStore, ProjectTeamStore team) : Endpoint<PageQuery, IResult>
{
    public override void Configure()
    {
        Get("/projects");
        AuthenticateInHandler();
        Tags("Projects");
        Summary("List projects");
        Description("Lists the projects the signed-in user owns or is a member of, each with the caller's role (owner, admin, member or viewer), with limit/cursor paging; an API key sees only its own project.");
        Produces<ProjectListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(PageQuery request, CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user => await ListForUserAsync(user.UserId, CursorPagination.Parse(request), cancellationToken),
            AuthenticatedApiKey key when (key.Scopes & (ApiKeyScopes.MetricsRead | ApiKeyScopes.DbRead)) == ApiKeyScopes.None =>
                RequestAuth.ErrorResult(
                    StatusCodes.Status403Forbidden,
                    "insufficient_scope",
                    $"This API key lacks the '{ApiKeyScopePolicy.MetricsReadScope}' or '{ApiKeyScopePolicy.DbReadScope}' scope required for this operation."),
            AuthenticatedApiKey key => CursorPagination.Parse(request) switch
            {
                PageRequest { Offset: 0 } => await SingleProjectForKeyAsync(key.ProjectId, cancellationToken),
                PageRequest => Results.Json(new ProjectListResponse([]), ServerJson.Options),
                PageRequestInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            },
            UnauthorizedCaller u => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", u.Reason),
        };
    }

    private async ValueTask<IResult> ListForUserAsync(string userId, PageRequestOutcome paging, CancellationToken cancellationToken) =>
        paging switch
        {
            PageRequest page => await ListMembershipsAsync(userId, page, cancellationToken),
            PageRequestInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
        };

    private async ValueTask<IResult> ListMembershipsAsync(string userId, PageRequest page, CancellationToken cancellationToken)
    {
        var memberships = await team.ListMembershipsForUserAsync(userId, cancellationToken);
        return memberships switch
        {
            IReadOnlyList<ProjectMembership> items => await ListPageAsync(userId, RolesByProject(items), page, cancellationToken),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private static Dictionary<string, string> RolesByProject(IReadOnlyList<ProjectMembership> memberships)
    {
        var roles = new Dictionary<string, string>(memberships.Count, StringComparer.Ordinal);
        foreach (var membership in memberships)
        {
            if (membership.Role != ProjectRole.None)
            {
                roles[membership.ProjectId] = ProjectRoles.Name(membership.Role);
            }
        }

        return roles;
    }

    private async ValueTask<IResult> ListPageAsync(string userId, Dictionary<string, string> roles, PageRequest page, CancellationToken cancellationToken)
    {
        var res = await systemStore.ListAccessibleProjectsAsync(userId, roles, page, cancellationToken);
        return res switch
        {
            ItemPage<ProjectInfo> items => Results.Json(new ProjectListResponse(items.Items, items.NextCursor), ServerJson.Options),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> SingleProjectForKeyAsync(string projectId, CancellationToken cancellationToken)
    {
        var res = await systemStore.GetProjectAsync(projectId, cancellationToken);
        return res switch
        {
            ProjectInfo p => Results.Json(new ProjectListResponse([p]), ServerJson.Options),
            SystemNotFound => Results.Json(new ProjectListResponse([]), ServerJson.Options),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }
}
