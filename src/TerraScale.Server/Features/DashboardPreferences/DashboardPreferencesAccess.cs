using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.DashboardPreferences;

public sealed class DashboardPreferencesAccess(RequestAuth auth, ProjectTeamStore team, ServerConfig config, DashboardPreferencesStore store)
{
    public async ValueTask<DashboardAccessOutcome> AuthorizeMemberAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        DashboardPreferencesHttp.NoStore(context);
        if (!config.PlatformSplit)
        {
            return Unavailable();
        }

        var granted = await auth.AuthorizeUserRoleAsync(context, DashboardPreferencesHttp.Route(context, "projectId"), cancellationToken);
        return granted switch
        {
            ProjectRoleGranted role => new DashboardCaller(role.Project.Id, role.User.UserId, role.Role >= ProjectRole.Admin),
            AccessDenied denied => denied,
        };
    }

    public async ValueTask<DashboardAccessOutcome> AuthorizeSharedEditorAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        DashboardPreferencesHttp.NoStore(context);
        if (!config.PlatformSplit)
        {
            return Unavailable();
        }

        if (store.Legacy)
        {
            context.Response.Headers.RetryAfter = "30";
            return new AccessDenied(503, new ApiError("dashboard_migrating", "Saved views are being migrated. Retry shortly."));
        }

        var granted = await auth.AuthorizeUserRoleAsync(context, DashboardPreferencesHttp.Route(context, "projectId"), cancellationToken);
        return granted switch
        {
            ProjectRoleGranted role when role.Role == ProjectRole.Owner && string.Equals(role.Project.OwnerId, role.User.UserId, StringComparison.Ordinal) =>
                new DashboardCaller(role.Project.Id, role.User.UserId, role.Role >= ProjectRole.Admin),
            ProjectRoleGranted role when role.Role >= ProjectRole.Admin => await RecheckAdminAsync(role, cancellationToken),
            ProjectRoleGranted role => new AccessDenied(
                StatusCodes.Status403Forbidden,
                new ApiError("insufficient_role", ProjectRoles.InsufficientMessage(role.Role, ProjectRole.Admin))),
            AccessDenied denied => denied,
        };
    }

    private async ValueTask<DashboardAccessOutcome> RecheckAdminAsync(ProjectRoleGranted role, CancellationToken cancellationToken)
    {
        var membership = await team.GetMembershipAsync(role.Project.Id, role.User.UserId, cancellationToken);
        return membership switch
        {
            ProjectMembership member when member.Role >= ProjectRole.Admin => new DashboardCaller(role.Project.Id, role.User.UserId, role.Role >= ProjectRole.Admin),
            ProjectMembership member => new AccessDenied(
                StatusCodes.Status403Forbidden,
                new ApiError("insufficient_role", ProjectRoles.InsufficientMessage(member.Role, ProjectRole.Admin))),
            ProjectNonMember => new AccessDenied(
                StatusCodes.Status403Forbidden,
                new ApiError("forbidden", "You do not have access to this project.")),
            SystemStorageError s => new AccessDenied(StatusCodes.Status500InternalServerError, new ApiError("storage_error", s.Message)),
        };
    }

    private static AccessDenied Unavailable() =>
        new(StatusCodes.Status404NotFound, new ApiError("dashboard_preferences_unavailable", "Saved views and console preferences are not enabled on this server."));
}
