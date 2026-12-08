using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

public sealed class RemoveProjectMemberEndpoint(
    MemberRemovalPlanner planner,
    ProjectTeamStore team,
    AuditStore audit,
    AuthLedger ledger,
    MemberCredentialOffboarding offboarding) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/members/{userId}");
        AuthenticateInHandler();
        Tags(ProjectTeamHttp.Tag);
        Summary("Remove project member");
        Description("Removes a member from the project. The owner or an admin can remove members, only the owner can remove admins, and any member can remove themselves to leave the project. The owner cannot be removed. Removal revokes everything the member created or knows the secret of: their API keys, their OAuth clients with every code and refresh token those clients issued, their webhooks (deleted, so the target URL and signing secret they know stop working), and the pending invites they sent. An owner or admin removing someone else can keep specific credentials by listing their ids in ?keep=id1,id2 (API key ids, webhook ids or OAuth client ids); any other id is a 400. The response lists every credential revoked and every credential kept. Revocations are recorded in replicated ledgers, so no later write on another node brings them back. The kept ids are recorded with the removal: repeating the call finishes an interrupted removal, keeps what the removal kept, and returns 404 only once nothing is left to revoke. An API key, OAuth client, webhook or pending invite the member created, rotated or re-pointed on another node that had not yet seen the removal is revoked on every node once the removal reaches it, unless the removal kept it; each credential records the membership it was made under, so credentials made after the member is invited back are untouched. Not covered: an invite accepted on another node before that node saw the removal stays a membership and must be removed by hand, and a removal made on a node running the previous version catches these late credentials only when it is repeated after the upgrade. GET /projects/{projectId}/members/{userId}/removal-preview returns the same lists without changing anything.");
        Produces<RemovedProjectMemberResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var revokeCreated = HttpContext.Request.Query["revokeCreated"].ToString();
        if (revokeCreated is "false" or "False" or "0")
        {
            return MemberRemovalPlanner.Validation("revokeCreated=false is no longer supported: removal always revokes what the member created; list the credentials to keep in keep=id1,id2.");
        }

        if (revokeCreated.Length > 0 && revokeCreated is not ("1" or "true" or "True"))
        {
            return MemberRemovalPlanner.Validation("revokeCreated must be true when given; list the credentials to keep in keep=id1,id2.");
        }

        var plan = await planner.PlanAsync(HttpContext, cancellationToken);
        return plan switch
        {
            ActiveRemovalPlan active => await OffboardAsync(active, cancellationToken),
            ResumedRemovalPlan resumed => await ResumeAsync(resumed, cancellationToken),
            RemovalRefused refused => refused.Result,
        };
    }

    private async ValueTask<IResult> OffboardAsync(ActiveRemovalPlan plan, CancellationToken cancellationToken)
    {
        var member = plan.Member;
        var committed = await offboarding.CommitAsync(HttpContext, member, plan.Split.Revoke, plan.Keep, cancellationToken);
        return committed switch
        {
            MemberOffboardingApplied applied => await CompleteAsync(member.ProjectId, member.UserId, ProjectRoles.Name(member.Role), plan.Leaving, plan.Credentials, plan.Split, applied, resumed: false),
            OffboardingDeferred => await SequentialAsync(member, plan.Leaving, plan.Credentials, plan.Split, plan.Keep, cancellationToken),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> SequentialAsync(
        ProjectMembership member,
        bool leaving,
        MemberCredentials credentials,
        MemberCredentialSplit split,
        IReadOnlySet<string> keep,
        CancellationToken cancellationToken)
    {
        var removed = await team.RemoveAsync(member, keep, cancellationToken);
        if (removed is SystemStorageError removeFailure)
        {
            return RequestAuth.StorageErrorResult(removeFailure.Message);
        }

        var revoked = await offboarding.RevokeAsync(HttpContext, member.ProjectId, member.UserId, split.Revoke, cancellationToken);
        return revoked switch
        {
            MemberOffboardingApplied => await CompleteAsync(
                member.ProjectId,
                member.UserId,
                ProjectRoles.Name(member.Role),
                leaving,
                credentials,
                split,
                new MemberOffboardingApplied(split.Revoke.Entries),
                resumed: removed is SystemNotFound),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> ResumeAsync(ResumedRemovalPlan plan, CancellationToken cancellationToken)
    {
        if (plan.RecordKeep
            && await ledger.WriteAsync([ledger.RecordRemoval(plan.ProjectId, plan.UserId, plan.Keep)], cancellationToken) is { } keepFailure)
        {
            return RequestAuth.StorageErrorResult(keepFailure.Message);
        }

        var revoked = await offboarding.RevokeAsync(HttpContext, plan.ProjectId, plan.UserId, plan.Split.Revoke, cancellationToken);
        return revoked switch
        {
            MemberOffboardingApplied => await CompleteAsync(plan.ProjectId, plan.UserId, null, leaving: false, plan.Credentials, plan.Split, new MemberOffboardingApplied(plan.Split.Revoke.Entries), resumed: true),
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

    private static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);
}
