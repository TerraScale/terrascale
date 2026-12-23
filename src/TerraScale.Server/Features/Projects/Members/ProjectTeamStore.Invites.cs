using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

public sealed partial class ProjectTeamStore
{
    public const string InviteTokenPrefix = "ts_inv_";
    public const int MaxPendingInvites = 200;
    public const int MaxInviteTokenLength = 128;

    public static readonly TimeSpan InviteLifetime = TimeSpan.FromDays(7);

    private const string InvalidInviteMessage = "This invite is invalid, was already used, or has expired. Ask a project admin for a new invite.";

    private readonly union PendingInvitesOutcome(StoredDocument[], SystemStorageError);

    private readonly union UserByEmailOutcome(StoredDocument, SystemNotFound, SystemStorageError);

    private readonly record struct ResolvedInvite(ProjectInviteInfo Invite, string TokenHash, string ProjectName, string OwnerId);

    private readonly union ResolveInviteOutcome(ResolvedInvite, SystemNotFound, InviteEmailMismatch, SystemConflict, SystemStorageError);

    public async ValueTask<InviteListOutcome> ListPendingInvitesAsync(string projectId, CancellationToken cancellationToken)
    {
        var pending = await PendingInviteDocsAsync(projectId, cancellationToken);
        return pending switch
        {
            StoredDocument[] docs => (IReadOnlyList<ProjectInviteInfo>)[.. docs.Select(ToInvite)],
            SystemStorageError s => s,
        };
    }

    public async ValueTask<InviteListOutcome> ListPendingInvitesCreatedByAsync(string projectId, string userId, string? invitedBy, CancellationToken cancellationToken)
    {
        var createdBy = invitedBy is { Length: > 0 } creator
            ? Or(Eq("invited_by", creator), Eq(CredentialAuthor.UserField, userId))
            : Eq(CredentialAuthor.UserField, userId);

        var res = await engine.QueryAsync(
            SystemStore.SystemDb,
            InvitesCollection,
            new QueryRequest(
                Where: And(Eq("project_id", projectId), createdBy, new FilterNode(FilterOperator.IsNull, "accepted_at")),
                Sort: [new SortSpec("created_at", SortDirection.Desc), new SortSpec("id")],
                Limit: MaxPendingInvites * 2,
                IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse r => (IReadOnlyList<ProjectInviteInfo>)[.. r.Items.Where(IsUsable).Select(ToInvite)],
            CollectionNotFound nf => Missing(nf),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<InviteLookupOutcome> GetPendingInviteAsync(string projectId, string inviteId, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(inviteId))
        {
            return new SystemNotFound($"Invite '{inviteId}' not found.");
        }

        var res = await engine.GetDocumentAsync(SystemStore.SystemDb, InvitesCollection, inviteId, cancellationToken: cancellationToken);
        return res switch
        {
            StoredDocument doc when IsPendingFor(doc, projectId) => ToInvite(doc),
            StoredDocument => new SystemNotFound($"Invite '{inviteId}' not found."),
            DocumentNotFound => new SystemNotFound($"Invite '{inviteId}' not found."),
            EngineValidationFailure => new SystemNotFound($"Invite '{inviteId}' not found."),
            CollectionNotFound nf => Missing(nf),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<DeleteRecordOutcome> RevokeInviteAsync(ProjectInviteInfo invite, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invite);
        var deleted = await engine.DeleteDocumentAsync(SystemStore.SystemDb, InvitesCollection, invite.Id, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => true,
            DocumentNotFound => new SystemNotFound($"Invite '{invite.Id}' not found."),
            CollectionNotFound nf => Missing(nf),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<InviteCreateOutcome> CreateInviteAsync(
        ProjectInfo project,
        string? rawEmail,
        ProjectRole role,
        ProjectRole callerRole,
        string invitedBy,
        CredentialAuthor? author,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (AccountRules.NormalizeEmail(rawEmail) is not { } email)
        {
            return new SystemValidation("A valid email address is required.");
        }

        if (role is not (ProjectRole.Admin or ProjectRole.Member or ProjectRole.Viewer))
        {
            return new SystemValidation($"role must be one of {ProjectRoles.AssignableDescription}.");
        }

        var existing = await FindUserByEmailAsync(email, cancellationToken);
        var conflict = existing switch
        {
            StoredDocument user when user.Id == project.OwnerId => (InviteCreateOutcome?)new SystemConflict($"{email} already owns this project."),
            StoredDocument user => await MemberConflictAsync(project.Id, user.Id, email, cancellationToken),
            SystemNotFound => null,
            SystemStorageError s => s,
        };
        if (conflict is { } blocked)
        {
            return blocked;
        }

        var pending = await PendingInviteDocsAsync(project.Id, cancellationToken);
        return pending switch
        {
            StoredDocument[] docs => await ReplaceAndInsertAsync(project.Id, email, role, callerRole, invitedBy, author, docs, cancellationToken),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<InvitePreviewOutcome> PreviewInviteAsync(AuthenticatedUser user, string? token, CancellationToken cancellationToken) =>
        await ResolveInviteAsync(user, token, cancellationToken) switch
        {
            ResolvedInvite resolved => await billingStore.CheckTeamAccessAsync(resolved.OwnerId, resolved.Invite.ProjectId, cancellationToken) switch
            {
                QuotaAvailable => await GetMembershipAsync(resolved.Invite.ProjectId, user.UserId, cancellationToken) switch
                {
                    ProjectMembership => new SystemConflict("You are already a member of this project."),
                    ProjectNonMember => new ProjectInvitePreview(resolved.ProjectName, resolved.Invite.Role, resolved.Invite.ExpiresAt),
                    SystemStorageError error => error,
                },
                PlanLimitExceeded exceeded => exceeded,
                BillingStorageError error => new SystemStorageError(error.Message),
            },
            SystemNotFound missing => missing,
            InviteEmailMismatch mismatch => mismatch,
            SystemConflict conflict => conflict,
            SystemStorageError storage => storage,
        };

    public async ValueTask<InviteAcceptOutcome> AcceptInviteAsync(AuthenticatedUser user, string? token, CancellationToken cancellationToken) =>
        await ResolveInviteAsync(user, token, cancellationToken) switch
        {
            ResolvedInvite resolved => await JoinAsync(user, resolved.Invite, resolved.TokenHash, resolved.OwnerId, cancellationToken),
            SystemNotFound missing => missing,
            InviteEmailMismatch mismatch => mismatch,
            SystemConflict conflict => conflict,
            SystemStorageError storage => storage,
        };

    private async ValueTask<ResolveInviteOutcome> ResolveInviteAsync(AuthenticatedUser user, string? token, CancellationToken cancellationToken)
    {
        if (token is not { Length: > 0 and <= MaxInviteTokenLength } raw || !raw.StartsWith(InviteTokenPrefix, StringComparison.Ordinal))
        {
            return new SystemNotFound(InvalidInviteMessage);
        }

        var res = await engine.QueryAsync(
            SystemStore.SystemDb,
            InvitesCollection,
            new QueryRequest(Where: Eq("token_hash", crypto.HashToken(raw)), Limit: 1, IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse r when r.Items.Count == 1 && IsUsable(r.Items[0]) => await ResolveInviteProjectAsync(user, r.Items[0], cancellationToken),
            QueryResponse => new SystemNotFound(InvalidInviteMessage),
            CollectionNotFound nf => Missing(nf),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<ResolveInviteOutcome> ResolveInviteProjectAsync(AuthenticatedUser user, StoredDocument inviteDoc, CancellationToken cancellationToken)
    {
        var invite = ToInvite(inviteDoc);
        if (PlatformIdentity.IsPlatformProject(invite.ProjectId))
        {
            return new SystemNotFound(InvalidInviteMessage);
        }

        if (!string.Equals(AccountRules.NormalizeEmail(user.Email), invite.Email, StringComparison.Ordinal))
        {
            return new InviteEmailMismatch("This invite was sent to a different email address. Sign in with the invited account to accept it.");
        }

        var project = await engine.GetDocumentAsync(SystemStore.SystemDb, ProjectsCollection, invite.ProjectId, cancellationToken: cancellationToken);
        return project switch
        {
            StoredDocument doc when SystemDocuments.ReadString(doc, "personal_owner") is { Length: > 0 } =>
                new SystemNotFound(InvalidInviteMessage),
            StoredDocument doc when SystemDocuments.ReadString(doc, "owner_id") == user.UserId =>
                new SystemConflict("You already own this project."),
            StoredDocument doc => new ResolvedInvite(
                invite,
                SystemDocuments.ReadRequiredString(inviteDoc, "token_hash"),
                SystemDocuments.ReadRequiredString(doc, "name"),
                SystemDocuments.ReadRequiredString(doc, "owner_id")),
            DocumentNotFound => new SystemNotFound(InvalidInviteMessage),
            EngineValidationFailure => new SystemNotFound(InvalidInviteMessage),
            CollectionNotFound nf => Missing(nf),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<InviteAcceptOutcome> JoinAsync(
        AuthenticatedUser user,
        ProjectInviteInfo invite,
        string inviteTokenHash,
        string ownerId,
        CancellationToken cancellationToken)
    {
        if (fence.Pending(invite.ProjectId) is not null)
        {
            return new SystemConflict("This project is moving to another account. Invites to it can be accepted after the move, if the new owner keeps them.");
        }

        await using var lease = await billingStore.AcquireOwnerQuotaGateAsync(ownerId, cancellationToken);
        var quota = await billingStore.CheckTeamAccessAsync(ownerId, invite.ProjectId, cancellationToken);
        InviteAcceptOutcome? blocked = quota switch
        {
            QuotaAvailable => null,
            PlanLimitExceeded exceeded => exceeded,
            BillingStorageError s => new SystemStorageError(s.Message),
        };
        if (blocked is { } denied)
        {
            return denied;
        }

        var previous = await engine.QueryAsync(
            SystemStore.SystemDb,
            MembersCollection,
            new QueryRequest(Where: And(Eq("project_id", invite.ProjectId), Eq("user_id", user.UserId)), Limit: 1, IncludeTotal: false),
            cancellationToken);
        return previous switch
        {
            QueryResponse r when r.Items.Count == 1 => await JoinOverAsync(user, invite, inviteTokenHash, ToMembership(r.Items[0]), cancellationToken),
            QueryResponse => await CommitJoinAsync(user, invite, inviteTokenHash, ghostId: null, cancellationToken),
            CollectionNotFound nf => Missing(nf),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<InviteAcceptOutcome> JoinOverAsync(
        AuthenticatedUser user,
        ProjectInviteInfo invite,
        string inviteTokenHash,
        ProjectMembership previous,
        CancellationToken cancellationToken)
    {
        var active = await ActiveOnlyAsync([previous], cancellationToken);
        return active switch
        {
            ProjectMembership[] { Length: 1 } => new SystemConflict("You are already a member of this project."),
            ProjectMembership[] => await CommitJoinAsync(
                user,
                invite,
                inviteTokenHash,
                string.Equals(previous.Id, MembershipDocumentId(invite.ProjectId, user.UserId), StringComparison.Ordinal) ? null : previous.Id,
                cancellationToken),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<InviteAcceptOutcome> CommitJoinAsync(
        AuthenticatedUser user,
        ProjectInviteInfo invite,
        string inviteTokenHash,
        string? ghostId,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        if (invite.ExpiresAt <= now)
        {
            return new SystemNotFound(InvalidInviteMessage);
        }

        var grant = crypto.GenerateUrlSafeToken(16);
        var member = SystemDocuments.BuildJson(new Dictionary<string, object?>
        {
            ["project_id"] = invite.ProjectId,
            ["user_id"] = user.UserId,
            ["role"] = invite.Role,
            ["invited_by"] = invite.InvitedBy,
            ["created_at"] = SystemDocuments.Timestamp(now),
            [GrantField] = grant,
        });
        var accepted = SystemDocuments.BuildJson(new Dictionary<string, object?> { ["accepted_at"] = SystemDocuments.Timestamp(now) });
        List<TransactionOperation> operations = ghostId is null ? [] : [new TransactionOperation(TransactionOpKind.Delete, MembersCollection, ghostId)];
        operations.Add(new TransactionOperation(TransactionOpKind.Upsert, MembersCollection, MembershipDocumentId(invite.ProjectId, user.UserId), member));
        operations.Add(new TransactionOperation(TransactionOpKind.Update, InvitesCollection, invite.Id, accepted));
        var redemption = new Redemption(RedemptionKind.ProjectInvite, inviteTokenHash, user.UserId, grant, user.UserId, invite.ExpiresAt);
        operations.Add(ledger.Redeem(redemption));
        var tx = await CommitMembershipAsync(operations, cancellationToken);
        return tx switch
        {
            TransactionResponse => await AcceptedUnlessReusedAsync(invite, inviteTokenHash, cancellationToken),
            UniqueConstraintFailure => await RejectReplayedInviteAsync(redemption, cancellationToken),
            ForeignKeyFailure => new SystemNotFound(InvalidInviteMessage),
            DocumentNotFound => new SystemNotFound(InvalidInviteMessage),
            CollectionNotFound nf => Missing(nf),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<InviteAcceptOutcome> RejectReplayedInviteAsync(Redemption redemption, CancellationToken cancellationToken)
    {
        var replay = await ledger.ResolveReplayAsync([redemption], cancellationToken);
        return replay switch
        {
            NoReplay => new SystemConflict("You are already a member of this project."),
            ReuseDetected => new SystemNotFound(InvalidInviteMessage),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<InviteAcceptOutcome> AcceptedUnlessReusedAsync(ProjectInviteInfo invite, string inviteTokenHash, CancellationToken cancellationToken)
    {
        var reuse = await ledger.ResolveReuseAsync(inviteTokenHash, cancellationToken);
        return reuse switch
        {
            ReuseDetected { Revoked: true } => new SystemNotFound(InvalidInviteMessage),
            ReuseDetected => new AcceptedProjectInviteResponse(invite.ProjectId, invite.Role),
            SingleRedemption => new AcceptedProjectInviteResponse(invite.ProjectId, invite.Role),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<InviteCreateOutcome> ReplaceAndInsertAsync(
        string projectId,
        string email,
        ProjectRole role,
        ProjectRole callerRole,
        string invitedBy,
        CredentialAuthor? author,
        StoredDocument[] pending,
        CancellationToken cancellationToken)
    {
        var sameEmail = pending.Where(doc => SystemDocuments.ReadString(doc, "email") == email).ToArray();
        if (callerRole != ProjectRole.Owner
            && sameEmail.Any(doc => ProjectRoles.ParseAssignable(SystemDocuments.ReadString(doc, "role")) == ProjectRole.Admin))
        {
            return new InviteRoleForbidden("Only the project owner can replace a pending admin invite.");
        }

        if (pending.Length - sameEmail.Length >= MaxPendingInvites)
        {
            return new SystemConflict($"A project can have at most {MaxPendingInvites} pending invites. Revoke unused invites first.");
        }

        var token = InviteTokenPrefix + crypto.GenerateUrlSafeToken(32);
        var now = timeProvider.GetUtcNow();
        var fields = new Dictionary<string, object?>
        {
            ["project_id"] = projectId,
            ["email"] = email,
            ["role"] = ProjectRoles.Name(role),
            ["token_hash"] = crypto.HashToken(token),
            ["invited_by"] = invitedBy,
            ["expires_at"] = SystemDocuments.Timestamp(now.Add(InviteLifetime)),
            ["created_at"] = SystemDocuments.Timestamp(now),
        };
        author?.WriteTo(fields);
        var operations = new List<TransactionOperation>(sameEmail.Length + 1);
        foreach (var doc in sameEmail)
        {
            operations.Add(new TransactionOperation(TransactionOpKind.Delete, InvitesCollection, doc.Id));
        }

        operations.Add(new TransactionOperation(TransactionOpKind.Create, InvitesCollection, Data: SystemDocuments.BuildJson(fields)));
        var inserted = await engine.ExecuteTransactionAsync(SystemStore.SystemDb, new TransactionRequest(operations), cancellationToken);
        return inserted switch
        {
            TransactionResponse result when result.Results[^1].Document is { } created => new CreatedProjectInvite(ToInvite(created), token),
            TransactionResponse => new SystemStorageError("The invite transaction returned no invite."),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure => new SystemValidation($"Project '{projectId}' no longer exists."),
            EngineValidationFailure v => new SystemValidation(v.Message),
            CollectionNotFound nf => Missing(nf),
            DocumentNotFound => new SystemConflict("The pending invite changed. Refresh the team list and try again."),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<InviteCreateOutcome?> MemberConflictAsync(string projectId, string userId, string email, CancellationToken cancellationToken)
    {
        var membership = await GetMembershipAsync(projectId, userId, cancellationToken);
        return membership switch
        {
            ProjectMembership => new SystemConflict($"{email} is already a member of this project."),
            ProjectNonMember => null,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<UserByEmailOutcome> FindUserByEmailAsync(string email, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            SystemStore.AuthDb,
            UsersCollection,
            new QueryRequest(Where: Eq("email", email), Limit: 1, IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse r when r.Items.Count == 1 => r.Items[0],
            QueryResponse => new SystemNotFound(email),
            CollectionNotFound nf => Missing(nf),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<PendingInvitesOutcome> PendingInviteDocsAsync(string projectId, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            SystemStore.SystemDb,
            InvitesCollection,
            new QueryRequest(
                Where: And(Eq("project_id", projectId), new FilterNode(FilterOperator.IsNull, "accepted_at")),
                Sort: [new SortSpec("created_at", SortDirection.Desc), new SortSpec("id")],
                Limit: MaxPendingInvites * 2,
                IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse r => r.Items.Where(IsUsable).ToArray(),
            CollectionNotFound nf => Missing(nf),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private bool IsPendingFor(StoredDocument doc, string projectId) =>
        string.Equals(SystemDocuments.ReadString(doc, "project_id"), projectId, StringComparison.Ordinal) && IsUsable(doc);

    private bool IsUsable(StoredDocument doc) =>
        SystemDocuments.ReadString(doc, "accepted_at") is null
        && SystemDocuments.ReadTimestamp(doc, "expires_at") is { } expires
        && expires > timeProvider.GetUtcNow();

    public async ValueTask<int> PruneExpiredInvitesAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var cutoffValue = SystemDocuments.ToElement(SystemDocuments.Timestamp(cutoff));
        var filter = new FilterNode(
            FilterOperator.Or,
            Children:
            [
                new FilterNode(FilterOperator.Lt, "expires_at", cutoffValue),
                new FilterNode(FilterOperator.Lt, "accepted_at", cutoffValue),
            ]);
        var res = await engine.QueryAsync(
            SystemStore.SystemDb,
            InvitesCollection,
            new QueryRequest(Where: filter, Limit: 500, IncludeTotal: false),
            cancellationToken);
        if (res is not QueryResponse page)
        {
            return 0;
        }

        var removed = 0;
        for (var i = 0; i < page.Items.Count; i++)
        {
            var deleted = await engine.DeleteDocumentAsync(SystemStore.SystemDb, InvitesCollection, page.Items[i].Id, cancellationToken);
            if (deleted is DocumentDeleted)
            {
                removed++;
            }
        }

        return removed;
    }

    private static ProjectInviteInfo ToInvite(StoredDocument doc) =>
        new(
            doc.Id,
            SystemDocuments.ReadRequiredString(doc, "project_id"),
            SystemDocuments.ReadRequiredString(doc, "email"),
            ProjectRoles.Name(ProjectRoles.ParseAssignable(SystemDocuments.ReadString(doc, "role"))),
            SystemDocuments.ReadRequiredString(doc, "invited_by"),
            SystemDocuments.ReadTimestamp(doc, "expires_at") ?? doc.CreatedAt,
            SystemDocuments.ReadTimestamp(doc, "created_at") ?? doc.CreatedAt);
}
