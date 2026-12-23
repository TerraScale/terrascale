using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects;

public readonly record struct OwnerSessionGranted(AuthenticatedUser User, ProjectInfo Project);

public readonly union OwnerSessionOutcome(OwnerSessionGranted, AccessDenied);

public static class OwnerSessionAccess
{
    public static async ValueTask<OwnerSessionOutcome> AuthorizeAsync(
        RequestAuth auth,
        SystemStore systemStore,
        HttpContext context,
        string projectId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(auth);
        var caller = await auth.ResolveCallerAsync(context, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user when auth.Fence.Refuse(projectId, user.UserId, ProjectRole.Owner, ApiKeyScopes.None, context.Request.Method, context.TraceIdentifier) is { } switching => switching,
            AuthenticatedUser user => await LookupOwnedProjectAsync(systemStore, context, user, projectId, cancellationToken),
            AuthenticatedApiKey => new AccessDenied(
                StatusCodes.Status403Forbidden,
                new ApiError("owner_session_required", "This operation requires the project owner's user session; project API keys are not accepted.")),
            UnauthorizedCaller u => new AccessDenied(StatusCodes.Status401Unauthorized, new ApiError(u.Code, u.Reason)),
        };
    }

    public static async ValueTask<OwnerSessionOutcome> AuthorizeAsync(
        RequestAuth auth,
        HttpContext context,
        string projectId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(auth);
        var outcome = await auth.AuthorizeUserRoleAsync(context, projectId, cancellationToken);
        return outcome switch
        {
            ProjectRoleGranted granted => new OwnerSessionGranted(granted.User, granted.Project),
            AccessDenied denied => denied,
        };
    }

    public static IResult Denied(AccessDenied denied) =>
        RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message);

    private static async ValueTask<OwnerSessionOutcome> LookupOwnedProjectAsync(
        SystemStore systemStore,
        HttpContext context,
        AuthenticatedUser user,
        string projectId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(systemStore);
        var lookup = await systemStore.GetProjectAsync(projectId, cancellationToken);
        return lookup switch
        {
            ProjectInfo project when project.OwnerId == user.UserId => Grant(context, user, project),
            ProjectInfo => new AccessDenied(StatusCodes.Status403Forbidden, new ApiError("forbidden", "You do not own this project.")),
            SystemNotFound nf => new AccessDenied(StatusCodes.Status404NotFound, new ApiError("project_not_found", nf.Message)),
            SystemStorageError s => new AccessDenied(StatusCodes.Status500InternalServerError, new ApiError("storage_error", s.Message)),
        };
    }

    private static OwnerSessionGranted Grant(HttpContext context, AuthenticatedUser user, ProjectInfo project)
    {
        RequestAuth.MarkAuthorizedProject(context, project.Id);
        return new OwnerSessionGranted(user, project);
    }
}
