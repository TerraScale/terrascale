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
    private const int MaxKept = 100;

    private readonly record struct RemovalRequest(IReadOnlySet<string> Keep);

    private readonly union RemovalRequestOutcome(RemovalRequest, Validation);

    private readonly record struct Validation(string Message);

    public override void Configure()
    {
        Delete("/projects/{projectId}/members/{userId}");
        AuthenticateInHandler();
        Tags(ProjectTeamHttp.Tag);
        Summary("Remove project member");
        Description("Removes a member from the project. The owner or an admin can remove members, only the owner can remove admins, and any member can remove themselves to leave the project. The owner cannot be removed. Removal revokes everything the member created or knows the secret of: their API keys, their OAuth clients with every code and refresh token those clients issued, their webhooks (deleted, so the target URL and signing secret they know stop working), and the pending invites they sent. An owner or admin removing someone else can keep specific credentials by listing their ids in ?keep=id1,id2 (API key ids, webhook ids or OAuth client ids); any other id is a 400. The response lists every credential revoked and every credential kept. Revocations are recorded in replicated ledgers, so no later write on another node brings them back. The membership and the revocations commit together; repeating the call finishes an interrupted removal and returns 404 only once nothing is left to revoke.");
        Produces<RemovedProjectMemberResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = ProjectTeamHttp.RouteValue(HttpContext, "projectId");
        var parsed = ParseRequest(HttpContext.Request.Query);
        if (parsed is Validation invalid)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message);
        }

        var request = parsed is RemovalRequest valid ? valid : new RemovalRequest(new HashSet<string>(StringComparer.Ordinal));
        var access = await auth.AuthorizeUserRoleAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => ProjectTeamHttp.Denied(denied),
            ProjectRoleGranted granted => await RemoveAsync(granted, ProjectTeamHttp.RouteValue(HttpContext, "userId"), request, cancellationToken),
        };
    }

    private async ValueTask<IResult> RemoveAsync(ProjectRoleGranted granted, string userId, RemovalRequest request, CancellationToken cancellationToken)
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

        if (leaving && request.Keep.Count > 0)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "keep is only accepted when an owner or admin removes another member; leaving revokes everything you created.");
        }

        var membership = await team.GetMembershipAsync(granted.Project.Id, userId, cancellationToken);
        return membership switch
        {
            ProjectMembership member when !leaving && member.Role == ProjectRole.Admin && granted.Role != ProjectRole.Owner =>
                ProjectTeamHttp.InsufficientRole("Only the project owner can remove admins."),
            ProjectMembership member => await OffboardAsync(member, leaving, request, cancellationToken),
            ProjectNonMember => await ResumeAsync(granted, userId, request, cancellationToken),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> OffboardAsync(ProjectMembership member, bool leaving, RemovalRequest request, CancellationToken cancellationToken)
    {
        var found = await offboarding.FindAsync(member.ProjectId, member.UserId, cancellationToken);
        if (found is SystemStorageError findFailure)
        {
            return RequestAuth.StorageErrorResult(findFailure.Message);
        }

        var credentials = found is MemberCredentials located ? located : MemberCredentials.None;
        var split = credentials.Split(request.Keep);
        if (split.Unknown.Count > 0)
        {
            return UnknownKept(split.Unknown);
        }

        var committed = await offboarding.CommitAsync(HttpContext, member, split.Revoke, cancellationToken);
        return committed switch
        {
            MemberOffboardingApplied applied => await CompleteAsync(member.ProjectId, member.UserId, ProjectRoles.Name(member.Role), leaving, credentials, split, applied, resumed: false),
            OffboardingDeferred => await SequentialAsync(member, leaving, credentials, split, cancellationToken),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> SequentialAsync(
        ProjectMembership member,
        bool leaving,
        MemberCredentials credentials,
        MemberCredentialSplit split,
        CancellationToken cancellationToken)
    {
        var removed = await team.RemoveAsync(member, cancellationToken);
        if (removed is SystemStorageError removeFailure)
        {
            return RequestAuth.StorageErrorResult(removeFailure.Message);
        }

        var revoked = await offboarding.RevokeAsync(HttpContext, member.ProjectId, member.UserId, split.Revoke, cancellationToken);
        return revoked switch
        {
            MemberOffboardingApplied applied => await CompleteAsync(
                member.ProjectId,
                member.UserId,
                ProjectRoles.Name(member.Role),
                leaving,
                credentials,
                split,
                applied,
                resumed: removed is SystemNotFound),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> ResumeAsync(ProjectRoleGranted granted, string userId, RemovalRequest request, CancellationToken cancellationToken)
    {
        var found = await offboarding.FindAsync(granted.Project.Id, userId, cancellationToken);
        if (found is SystemStorageError findFailure)
        {
            return RequestAuth.StorageErrorResult(findFailure.Message);
        }

        var credentials = found is MemberCredentials remaining ? remaining : MemberCredentials.None;
        var split = credentials.Split(request.Keep);
        if (split.Unknown.Count > 0 && !credentials.IsEmpty)
        {
            return UnknownKept(split.Unknown);
        }

        if (split.Revoke.IsEmpty)
        {
            return ProjectTeamHttp.MemberNotFound(userId);
        }

        var revoked = await offboarding.RevokeAsync(HttpContext, granted.Project.Id, userId, split.Revoke, cancellationToken);
        return revoked switch
        {
            MemberOffboardingApplied applied => await CompleteAsync(granted.Project.Id, userId, null, leaving: false, credentials, split, applied, resumed: true),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> CompleteAsync(
        string projectId,
        string userId,
        string? role,
        bool leaving,
        MemberCredentials created,
        MemberCredentialSplit split,
        MemberOffboardingApplied applied,
        bool resumed)
    {
        var revoked = MemberRevokedCredentials.Of(applied.Revoked);
        var invites = applied.Revoked.Count(static entry => entry.Kind == MemberCredentialKinds.Invite);
        var kept = split.Keep.Entries;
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
                ("deleted_webhooks", revoked.Webhooks > 0 ? Count(revoked.Webhooks) : null),
                ("deleted_oauth_clients", revoked.OAuthClients > 0 ? Count(revoked.OAuthClients) : null),
                ("revoked_invites", invites > 0 ? Count(invites) : null),
                ("kept", kept.Count > 0 ? string.Join(',', kept.Select(static entry => entry.Kind + ":" + entry.Id)) : null)));
        return ProjectTeamHttp.Json(new RemovedProjectMemberResponse(true, userId, created.Counts, revoked, applied.Revoked, kept));
    }

    private static RemovalRequestOutcome ParseRequest(IQueryCollection query)
    {
        var revokeCreated = query["revokeCreated"].ToString();
        if (revokeCreated is "false" or "False" or "0")
        {
            return new Validation("revokeCreated=false is no longer supported: removal always revokes what the member created; list the credentials to keep in keep=id1,id2.");
        }

        if (revokeCreated.Length > 0 && revokeCreated is not ("1" or "true" or "True"))
        {
            return new Validation("revokeCreated must be true when given; list the credentials to keep in keep=id1,id2.");
        }

        var keep = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in query["keep"])
        {
            foreach (var id in (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                keep.Add(id);
            }
        }

        return keep.Count > MaxKept
            ? new Validation($"keep lists at most {MaxKept} credential ids.")
            : new RemovalRequest(keep);
    }

    private static IResult UnknownKept(IReadOnlyList<string> unknown) =>
        RequestAuth.ErrorResult(
            StatusCodes.Status400BadRequest,
            "validation_error",
            $"keep names {string.Join(", ", unknown.Select(static id => $"'{id}'"))}, which is not an API key, webhook or OAuth client this member created.");

    private static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);
}
