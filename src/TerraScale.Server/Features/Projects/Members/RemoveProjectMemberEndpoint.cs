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
    private static readonly MemberCredentials NoCredentials = new([], [], [], []);

    public override void Configure()
    {
        Delete("/projects/{projectId}/members/{userId}");
        AuthenticateInHandler();
        Tags(ProjectTeamHttp.Tag);
        Summary("Remove project member");
        Description("Removes a member from the project. The owner or an admin can remove members, only the owner can remove admins, and any member can remove themselves to leave the project. The owner cannot be removed. The response counts the API keys, webhooks and OAuth clients the member created; pass ?revokeCreated=true to also revoke those API keys, disable those webhooks and delete those OAuth clients together with their grants. Pending invites the member created are always revoked. The membership and the credential removals commit together; repeating the call with ?revokeCreated=true finishes an interrupted removal and returns 404 only once nothing is left to revoke.");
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
            ProjectNonMember => revokeCreated ? await ResumeAsync(granted, userId, cancellationToken) : ProjectTeamHttp.MemberNotFound(userId),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> OffboardAsync(ProjectMembership member, bool leaving, bool revokeCreated, CancellationToken cancellationToken)
    {
        var found = await offboarding.FindAsync(member.ProjectId, member.UserId, cancellationToken);
        if (found is SystemStorageError findFailure)
        {
            return RequestAuth.StorageErrorResult(findFailure.Message);
        }

        var credentials = found is MemberCredentials located ? located : NoCredentials;
        var committed = await offboarding.CommitAsync(HttpContext, member, credentials, revokeCreated, cancellationToken);
        return committed switch
        {
            MemberOffboardingApplied applied => await CompleteAsync(member.ProjectId, member.UserId, ProjectRoles.Name(member.Role), leaving, credentials.Counts, applied, resumed: false),
            OffboardingDeferred => await SequentialAsync(member, leaving, revokeCreated, credentials, cancellationToken),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> SequentialAsync(
        ProjectMembership member,
        bool leaving,
        bool revokeCreated,
        MemberCredentials credentials,
        CancellationToken cancellationToken)
    {
        var removed = await team.RemoveAsync(member, cancellationToken);
        if (removed is SystemStorageError removeFailure)
        {
            return RequestAuth.StorageErrorResult(removeFailure.Message);
        }

        var revoked = await offboarding.RevokeAsync(HttpContext, member.ProjectId, member.UserId, credentials, revokeCreated, cancellationToken);
        return revoked switch
        {
            MemberOffboardingApplied applied => await CompleteAsync(
                member.ProjectId,
                member.UserId,
                ProjectRoles.Name(member.Role),
                leaving,
                credentials.Counts,
                applied,
                resumed: removed is SystemNotFound),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> ResumeAsync(ProjectRoleGranted granted, string userId, CancellationToken cancellationToken)
    {
        var found = await offboarding.FindAsync(granted.Project.Id, userId, cancellationToken);
        if (found is SystemStorageError findFailure)
        {
            return RequestAuth.StorageErrorResult(findFailure.Message);
        }

        var credentials = found is MemberCredentials remaining ? remaining : NoCredentials;
        if (credentials.IsEmpty)
        {
            return ProjectTeamHttp.MemberNotFound(userId);
        }

        var revoked = await offboarding.RevokeAsync(HttpContext, granted.Project.Id, userId, credentials, revokeCreated: true, cancellationToken);
        return revoked switch
        {
            MemberOffboardingApplied applied => await CompleteAsync(granted.Project.Id, userId, null, leaving: false, credentials.Counts, applied, resumed: true),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> CompleteAsync(
        string projectId,
        string userId,
        string? role,
        bool leaving,
        MemberCreatedCredentials created,
        MemberOffboardingApplied applied,
        bool resumed)
    {
        var revoked = applied.Revoked;
        await audit.RecordAsync(
            HttpContext,
            projectId,
            AuditActions.MemberRemoved,
            AuditTargets.Member,
            userId,
            AuditStore.Details(
                ("role", role),
                ("left", leaving ? "true" : null),
                ("resumed", resumed ? "true" : null),
                ("revoked_api_keys", revoked.ApiKeys > 0 ? Count(revoked.ApiKeys) : null),
                ("disabled_webhooks", revoked.Webhooks > 0 ? Count(revoked.Webhooks) : null),
                ("deleted_oauth_clients", revoked.OAuthClients > 0 ? Count(revoked.OAuthClients) : null),
                ("revoked_invites", applied.RevokedInvites > 0 ? Count(applied.RevokedInvites) : null)));
        return ProjectTeamHttp.Json(new RemovedProjectMemberResponse(true, userId, created, revoked));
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
