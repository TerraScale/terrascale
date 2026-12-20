using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

public sealed record ActiveRemovalPlan(ProjectMembership Member, bool Leaving, MemberCredentials Credentials, MemberCredentialSplit Split, IReadOnlySet<string> Keep);

public sealed record ResumedRemovalPlan(string ProjectId, string UserId, MemberCredentials Credentials, MemberCredentialSplit Split, IReadOnlySet<string> Keep, bool RecordKeep);

public readonly record struct RemovalRefused(IResult Result);

public readonly union MemberRemovalPlanOutcome(ActiveRemovalPlan, ResumedRemovalPlan, RemovalRefused);

public sealed class MemberRemovalPlanner(
    RequestAuth auth,
    ProjectTeamStore team,
    AuthLedger ledger,
    MemberCredentialOffboarding offboarding)
{
    public const int MaxKept = 100;

    private readonly union KeepOutcome(HashSet<string>, RemovalRefused);

    public async ValueTask<MemberRemovalPlanOutcome> PlanAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var parsed = ParseKeep(context.Request.Query);
        if (parsed is RemovalRefused refused)
        {
            return refused;
        }

        var keep = parsed is HashSet<string> listed ? listed : new HashSet<string>(StringComparer.Ordinal);
        var access = await auth.AuthorizeUserRoleAsync(context, ProjectTeamHttp.RouteValue(context, "projectId"), cancellationToken);
        return access switch
        {
            AccessDenied denied => new RemovalRefused(ProjectTeamHttp.Denied(denied)),
            ProjectRoleGranted granted => await PlanForAsync(granted, ProjectTeamHttp.RouteValue(context, "userId"), keep, cancellationToken),
        };
    }

    public static IResult Preview(MemberRemovalPlanOutcome plan) => plan switch
    {
        ActiveRemovalPlan active => Preview(active.Member.UserId, active.Credentials, active.Split),
        ResumedRemovalPlan resumed => Preview(resumed.UserId, resumed.Credentials, resumed.Split),
        RemovalRefused refused => refused.Result,
    };

    public static IResult Validation(string message) =>
        RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", message);

    private static IResult Preview(string userId, MemberCredentials created, MemberCredentialSplit split) =>
        ProjectTeamHttp.Json(new RemovedProjectMemberResponse(
            false,
            userId,
            created.Counts,
            MemberRevokedCredentials.Of(split.Revoke.Entries),
            split.Revoke.Entries,
            split.Keep.Entries));

    private async ValueTask<MemberRemovalPlanOutcome> PlanForAsync(ProjectRoleGranted granted, string userId, HashSet<string> keep, CancellationToken cancellationToken)
    {
        if (string.Equals(userId, granted.Project.OwnerId, StringComparison.Ordinal))
        {
            return new RemovalRefused(ProjectTeamHttp.OwnerImmutable("The project owner cannot be removed; delete the project instead."));
        }

        var leaving = string.Equals(userId, granted.User.UserId, StringComparison.Ordinal);
        if (!leaving && granted.Role < ProjectRole.Admin)
        {
            return new RemovalRefused(ProjectTeamHttp.InsufficientRole(ProjectRoles.InsufficientMessage(granted.Role, ProjectRole.Admin)));
        }

        if (leaving && keep.Count > 0)
        {
            return new RemovalRefused(Validation("keep is only accepted when an owner or admin removes another member; leaving revokes everything you created."));
        }

        var membership = await team.GetMembershipAsync(granted.Project.Id, userId, cancellationToken);
        return membership switch
        {
            ProjectMembership member when !leaving && member.Role == ProjectRole.Admin && granted.Role != ProjectRole.Owner =>
                new RemovalRefused(ProjectTeamHttp.InsufficientRole("Only the project owner can remove admins.")),
            ProjectMembership member => await ActiveAsync(member, leaving, keep, cancellationToken),
            ProjectNonMember => await ResumedAsync(granted.Project.Id, userId, keep, granted.Role == ProjectRole.Owner, cancellationToken),
            SystemStorageError s => new RemovalRefused(RequestAuth.StorageErrorResult(s.Message)),
        };
    }

    private async ValueTask<MemberRemovalPlanOutcome> ActiveAsync(ProjectMembership member, bool leaving, HashSet<string> keep, CancellationToken cancellationToken)
    {
        var found = await offboarding.FindAsync(member.ProjectId, member.UserId, cancellationToken);
        if (found is SystemStorageError findFailure)
        {
            return new RemovalRefused(RequestAuth.StorageErrorResult(findFailure.Message));
        }

        var credentials = found is MemberCredentials located ? located : MemberCredentials.None;
        var split = credentials.Split(keep);
        return split.Unknown.Count > 0
            ? new RemovalRefused(UnknownKept(split.Unknown))
            : new ActiveRemovalPlan(member, leaving, credentials, split, keep);
    }

    private async ValueTask<MemberRemovalPlanOutcome> ResumedAsync(string projectId, string userId, HashSet<string> requested, bool allowNewRecord, CancellationToken cancellationToken)
    {
        var found = await offboarding.FindAsync(projectId, userId, cancellationToken);
        if (found is SystemStorageError findFailure)
        {
            return new RemovalRefused(RequestAuth.StorageErrorResult(findFailure.Message));
        }

        var recorded = await ledger.RemovalAsync(projectId, userId, cancellationToken);
        if (recorded is SystemStorageError recordFailure)
        {
            return new RemovalRefused(RequestAuth.StorageErrorResult(recordFailure.Message));
        }

        if (!allowNewRecord && recorded is not MemberRemovalRecord)
        {
            return new RemovalRefused(ProjectTeamHttp.MemberNotFound(userId));
        }

        if (!allowNewRecord && recorded is MemberRemovalRecord prior && !prior.Keep.IsSupersetOf(requested))
        {
            return new RemovalRefused(ProjectTeamHttp.InsufficientRole("Only the project owner can add credentials to keep when resuming a removal."));
        }

        var credentials = found is MemberCredentials remaining ? remaining : MemberCredentials.None;
        var unknown = credentials.Split(requested).Unknown;
        if (unknown.Count > 0 && !credentials.IsEmpty)
        {
            return new RemovalRefused(UnknownKept(unknown));
        }

        var keep = new HashSet<string>(requested, StringComparer.Ordinal);
        if (recorded is MemberRemovalRecord removal)
        {
            keep.UnionWith(removal.Keep);
        }

        var split = credentials.Split(keep);
        if (split.Revoke.IsEmpty)
        {
            return new RemovalRefused(ProjectTeamHttp.MemberNotFound(userId));
        }

        var recordKeep = recorded is not MemberRemovalRecord previous || !previous.Keep.IsSupersetOf(keep);
        return new ResumedRemovalPlan(projectId, userId, credentials, split, keep, recordKeep);
    }

    private static KeepOutcome ParseKeep(IQueryCollection query)
    {
        var keep = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in query["keep"])
        {
            foreach (var id in (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                keep.Add(id);
            }
        }

        return keep.Count > MaxKept
            ? new RemovalRefused(Validation($"keep lists at most {MaxKept} credential ids."))
            : keep;
    }

    private static IResult UnknownKept(IReadOnlyList<string> unknown) =>
        Validation($"keep names {string.Join(", ", unknown.Select(static id => $"'{id}'"))}, which is not an API key, webhook or OAuth client this member created.");
}
