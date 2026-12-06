using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

public sealed class RemoveProjectMemberEndpoint(
    RequestAuth auth,
    ProjectTeamStore team,
    AuditStore audit,
    MemberCredentialOffboarding offboarding) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/members/{userId}");
        AuthenticateInHandler();
        Tags(ProjectTeamHttp.Tag);
        Summary("Remove project member");
        Description("Removes a member from the project. The owner or an admin can remove members, only the owner can remove admins, and any member can remove themselves to leave the project. The owner cannot be removed. The response counts the API keys, webhooks and OAuth clients the member created; pass ?revokeCreated=true to also revoke those API keys and disable those webhooks.");
        Produces<RemovedProjectMemberResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = ProjectTeamHttp.RouteValue(HttpContext, "projectId");
        if (ParseRevokeCreated(HttpContext.Request.Query["revokeCreated"].ToString()) is not { } revokeCreated)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "revokeCreated must be true or false.");
        }

        var access = await auth.AuthorizeUserRoleAsync(HttpContext, projectId, ProjectRole.Viewer, cancellationToken);
        return access switch
        {
            AccessDenied denied => ProjectTeamHttp.Denied(denied),
            ProjectRoleGranted granted => await RemoveAsync(granted, ProjectTeamHttp.RouteValue(HttpContext, "userId"), revokeCreated, cancellationToken),
        };
    }

    private async ValueTask<IResult> RemoveAsync(ProjectRoleGranted granted, string userId, bool revokeCreated, CancellationToken cancellationToken)
    {
        if (string.Equals(userId, granted.Project.OwnerId, StringComparison.Ordinal))
        {
            return ProjectTeamHttp.OwnerImmutable("The project owner cannot be removed; delete the project instead.");
        }

        var leaving = string.Equals(userId, granted.User.UserId, StringComparison.Ordinal);
        if (!leaving && granted.Role < ProjectRole.Admin)
        {
            return ProjectTeamHttp.InsufficientRole(ProjectRoles.InsufficientMessage(granted.Role, ProjectRole.Admin));
        }

        var membership = await team.GetMembershipAsync(granted.Project.Id, userId, cancellationToken);
        return membership switch
        {
            ProjectMembership member when !leaving && member.Role == ProjectRole.Admin && granted.Role != ProjectRole.Owner =>
                ProjectTeamHttp.InsufficientRole("Only the project owner can remove admins."),
            ProjectMembership member => await OffboardAsync(member, leaving, revokeCreated, cancellationToken),
            ProjectNonMember => ProjectTeamHttp.MemberNotFound(userId),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> OffboardAsync(ProjectMembership member, bool leaving, bool revokeCreated, CancellationToken cancellationToken)
    {
        var found = await offboarding.FindAsync(member.ProjectId, member.UserId, cancellationToken);
        return found switch
        {
            MemberCredentials credentials => await RevokeThenDeleteAsync(member, leaving, revokeCreated, credentials, cancellationToken),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> RevokeThenDeleteAsync(
        ProjectMembership member,
        bool leaving,
        bool revokeCreated,
        MemberCredentials credentials,
        CancellationToken cancellationToken)
    {
        if (!revokeCreated)
        {
            return await DeleteAsync(member, leaving, credentials.Counts, new MemberRevokedCredentials(0, 0), cancellationToken);
        }

        var revoked = await offboarding.RevokeAsync(HttpContext, member.ProjectId, member.UserId, credentials, cancellationToken);
        return revoked switch
        {
            MemberRevokedCredentials counts => await DeleteAsync(member, leaving, credentials.Counts, counts, cancellationToken),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> DeleteAsync(
        ProjectMembership member,
        bool leaving,
        MemberCreatedCredentials created,
        MemberRevokedCredentials revoked,
        CancellationToken cancellationToken)
    {
        var removed = await team.RemoveAsync(member, cancellationToken);
        return removed switch
        {
            bool => await CompleteAsync(member, leaving, created, revoked),
            SystemNotFound => ProjectTeamHttp.MemberNotFound(member.UserId),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> CompleteAsync(
        ProjectMembership member,
        bool leaving,
        MemberCreatedCredentials created,
        MemberRevokedCredentials revoked)
    {
        await audit.RecordAsync(
            HttpContext,
            member.ProjectId,
            AuditActions.MemberRemoved,
            AuditTargets.Member,
            member.UserId,
            AuditStore.Details(
                ("role", ProjectRoles.Name(member.Role)),
                ("left", leaving ? "true" : null),
                ("revoked_api_keys", revoked.ApiKeys > 0 ? Count(revoked.ApiKeys) : null),
                ("disabled_webhooks", revoked.Webhooks > 0 ? Count(revoked.Webhooks) : null)));
        return ProjectTeamHttp.Json(new RemovedProjectMemberResponse(true, member.UserId, created, revoked));
    }

    private static bool? ParseRevokeCreated(string raw) => raw switch
    {
        "" => false,
        _ when bool.TryParse(raw, out var value) => value,
        "1" => true,
        "0" => false,
        _ => null,
    };

    private static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);
}
