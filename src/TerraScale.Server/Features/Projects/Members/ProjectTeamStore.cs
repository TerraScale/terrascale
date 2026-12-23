using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

public sealed partial class ProjectTeamStore(
    DocumentEngine engine,
    CryptoService crypto,
    TimeProvider timeProvider,
    BillingStore billingStore,
    AuthLedger ledger,
    Transfers.OwnershipFence fence) : IServerInitializer
{
    public const string MembersCollection = "project_members";

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken) =>
        await InitializeAsync(cancellationToken) switch
        {
            TeamStoreReady => new StartupReady(),
            SystemStorageError failure => new StartupFailed("Project team store", failure.Message),
        };
    public const string InvitesCollection = "project_invites";
    private const int MembershipPageSize = 500;

    private const string UsersCollection = "users";
    private const string GrantField = "grant_id";
    private const string ProjectsCollection = "projects";

    private readonly union UserLookupOutcome(Dictionary<string, StoredDocument>, SystemStorageError);

    public async ValueTask<TeamStoreInitOutcome> InitializeAsync(CancellationToken cancellationToken)
    {
        var members = await EnsureAsync(MembersDefinition(), cancellationToken);
        if (members is { } membersFailure)
        {
            return membersFailure;
        }

        var grant = await EnsureTextFieldAsync(MembersCollection, GrantField, cancellationToken);
        if (grant is { } grantFailure)
        {
            return grantFailure;
        }

        var invites = await EnsureAsync(InvitesDefinition(), cancellationToken);
        if (invites is { } invitesFailure)
        {
            return invitesFailure;
        }

        foreach (var field in CredentialAuthor.Fields)
        {
            if (await EnsureTextFieldAsync(InvitesCollection, field, cancellationToken) is { } authorFailure)
            {
                return authorFailure;
            }
        }

        return new TeamStoreReady(2);
    }

    public async ValueTask<MembershipLookupOutcome> GetMembershipAsync(string projectId, string userId, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            SystemStore.SystemDb,
            MembersCollection,
            new QueryRequest(Where: And(Eq("project_id", projectId), Eq("user_id", userId)), Limit: 1, IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse r when r.Items.Count == 1 => await UnlessRevokedAsync(ToMembership(r.Items[0]), cancellationToken),
            QueryResponse => new ProjectNonMember(projectId, userId),
            CollectionNotFound nf => Missing(nf),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<UserMembershipsOutcome> ListMembershipsForUserAsync(string userId, CancellationToken cancellationToken) =>
        await ActiveMembershipsAsync(Eq("user_id", userId), cancellationToken) switch
        {
            ProjectMembership[] active => active.Where(static member => !PlatformIdentity.IsPlatformProject(member.ProjectId)).ToArray(),
            SystemStorageError s => s,
        };

    public async ValueTask<TeamMembersOutcome> ListMembersAsync(ProjectInfo project, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        var members = await ActiveMembershipsAsync(Eq("project_id", project.Id), cancellationToken);
        return members switch
        {
            ProjectMembership[] active => await WithUsersAsync(project, active, cancellationToken),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<ActiveMembershipsOutcome> ActiveMembershipsAsync(FilterNode filter, CancellationToken cancellationToken)
    {
        var memberships = new List<ProjectMembership>();
        var failure = await SystemDocuments.CollectAsync(
            engine,
            MembersCollection,
            new QueryRequest(
                Where: filter,
                Sort: [new SortSpec("created_at"), new SortSpec("id")],
                Limit: MembershipPageSize,
                IncludeTotal: false),
            memberships,
            ToMembership,
            maxRows: null,
            cancellationToken);
        return failure is { } error ? error : await ActiveOnlyAsync([.. memberships], cancellationToken);
    }

    public async ValueTask<MemberUpdateOutcome> UpdateRoleAsync(ProjectMembership membership, ProjectRole role, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(membership);
        var patch = SystemDocuments.BuildJson(new Dictionary<string, object?> { ["role"] = ProjectRoles.Name(role) });
        var updated = await engine.UpdateDocumentAsync(SystemStore.SystemDb, MembersCollection, membership.Id, patch, partial: true, cancellationToken);
        return updated switch
        {
            StoredDocument doc => ToMembership(doc),
            DocumentNotFound => new SystemNotFound($"User '{membership.UserId}' is not a member of this project."),
            CollectionNotFound nf => Missing(nf),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<DeleteRecordOutcome> RemoveAsync(ProjectMembership membership, IReadOnlyCollection<string> keep, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(membership);
        var written = await CommitMembershipAsync(
            [
                ledger.DenyMembership(membership.Grant, membership.UserId),
                ledger.RecordRemoval(membership.ProjectId, membership.UserId, keep),
                new TransactionOperation(TransactionOpKind.Delete, MembersCollection, membership.Id),
            ],
            cancellationToken);
        return written switch
        {
            TransactionResponse => true,
            DocumentNotFound dnf => new SystemNotFound(dnf.Id),
            CollectionNotFound nf => Missing(nf),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    internal async ValueTask<TransactionOutcome> CommitMembershipAsync(
        IReadOnlyList<TransactionOperation> operations,
        CancellationToken cancellationToken)
    {
        if (!PlatformStorage.IsSplit)
        {
            return await engine.ExecuteTransactionAsync(SystemStore.SystemDb, new TransactionRequest(operations), cancellationToken);
        }

        var auth = new List<TransactionOperation>();
        var system = new List<TransactionOperation>();
        foreach (var operation in operations)
        {
            var target = PlatformStorage.AuthCollections.Contains(operation.Collection) ? auth : system;
            target.Add(operation);
        }

        var recorded = await engine.ExecuteTransactionAsync(SystemStore.AuthDb, new TransactionRequest(auth), cancellationToken);
        return recorded switch
        {
            TransactionResponse => await engine.ExecuteTransactionAsync(SystemStore.SystemDb, new TransactionRequest(system), cancellationToken),
            DocumentNotFound missing => missing,
            CollectionNotFound missing => missing,
            EngineValidationFailure invalid => invalid,
            UniqueConstraintFailure conflict => conflict,
            ForeignKeyFailure foreign => foreign,
            StorageFailure failure => failure,
        };
    }

    public static string MembershipDocumentId(string projectId, string userId) =>
        "pm_" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(projectId + ":" + userId)))[..48];

    private async ValueTask<MembershipLookupOutcome> UnlessRevokedAsync(ProjectMembership membership, CancellationToken cancellationToken)
    {
        var active = await ActiveOnlyAsync([membership], cancellationToken);
        return active switch
        {
            ProjectMembership[] { Length: 1 } => membership,
            ProjectMembership[] => new ProjectNonMember(membership.ProjectId, membership.UserId),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<ActiveMembershipsOutcome> ActiveOnlyAsync(ProjectMembership[] memberships, CancellationToken cancellationToken)
    {
        if (memberships.Length == 0)
        {
            return memberships;
        }

        var denied = await ledger.DeniedGrantsAsync([.. memberships.Select(static membership => membership.Grant)], cancellationToken);
        return denied switch
        {
            IReadOnlySet<string> revoked => await FilterDeletedUsersAsync(
                memberships.Where(membership => !revoked.Contains(membership.Grant)).ToArray(),
                cancellationToken),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<ActiveMembershipsOutcome> FilterDeletedUsersAsync(ProjectMembership[] memberships, CancellationToken cancellationToken)
    {
        if (memberships.Length == 0)
        {
            return memberships;
        }

        var deleted = await ledger.DeletedUsersAmongAsync([.. memberships.Select(static membership => membership.UserId)], cancellationToken);
        return deleted switch
        {
            IReadOnlySet<string> gone => memberships.Where(membership => !gone.Contains(membership.UserId)).ToArray(),
            SystemStorageError s => s,
        };
    }

    private readonly union ActiveMembershipsOutcome(ProjectMembership[], SystemStorageError);

    private async ValueTask<SystemStorageError?> EnsureTextFieldAsync(string collection, string name, CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(SystemStore.SystemDb, collection, cancellationToken);
        var present = existing switch
        {
            CollectionDefinition definition => definition.Fields.Any(field => field.Name == name),
            CollectionNotFound => false,
            StorageFailure => false,
        };
        if (present)
        {
            return null;
        }

        var added = await engine.AddFieldAsync(SystemStore.SystemDb, collection, new FieldDefinition(name, FieldType.Text), cancellationToken);
        return added switch
        {
            CollectionDefinition => null,
            CollectionNotFound nf => Missing(nf),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<TeamMembersOutcome> WithUsersAsync(
        ProjectInfo project,
        ProjectMembership[] memberships,
        CancellationToken cancellationToken)
    {
        var ids = new List<string>(memberships.Length + 1) { project.OwnerId };
        ids.AddRange(memberships.Select(static membership => membership.UserId));
        var users = await LoadUsersAsync(ids, cancellationToken);
        return users switch
        {
            Dictionary<string, StoredDocument> byId => BuildMembers(project, memberships, byId),
            SystemStorageError s => s,
        };
    }

    private static ProjectMemberInfo[] BuildMembers(
        ProjectInfo project,
        ProjectMembership[] memberships,
        Dictionary<string, StoredDocument> byId)
    {
        var members = new List<ProjectMemberInfo>(memberships.Length + 1)
        {
            ToMember(byId, project.OwnerId, ProjectRoles.Owner, project.CreatedAt, null),
        };
        foreach (var membership in memberships)
        {
            members.Add(ToMember(byId, membership.UserId, ProjectRoles.Name(membership.Role), membership.CreatedAt, membership.InvitedBy));
        }

        return [.. members];
    }

    private async ValueTask<UserLookupOutcome> LoadUsersAsync(List<string> ids, CancellationToken cancellationToken)
    {
        var users = new Dictionary<string, StoredDocument>(ids.Count, StringComparer.Ordinal);
        foreach (var batch in ids.Distinct(StringComparer.Ordinal).Chunk(QueryLimits.MaxInValues))
        {
            var filter = new FilterNode(FilterOperator.In, "id", JsonSerializer.SerializeToElement(batch, ServerJson.Options));
            var result = await engine.QueryAsync(
                SystemStore.AuthDb,
                UsersCollection,
                new QueryRequest(Where: filter, Limit: batch.Length, IncludeTotal: false),
                cancellationToken);
            var failure = result switch
            {
                QueryResponse page => AppendUsers(page),
                CollectionNotFound nf => Missing(nf),
                EngineValidationFailure v => new SystemStorageError(v.Message),
                StorageFailure s => new SystemStorageError(s.Detail),
            };
            if (failure is { } error)
            {
                return error;
            }
        }

        return users;

        SystemStorageError? AppendUsers(QueryResponse page)
        {
            foreach (var user in page.Items)
            {
                users[user.Id] = user;
            }

            return null;
        }
    }

    private static ProjectMemberInfo ToMember(
        Dictionary<string, StoredDocument> users,
        string userId,
        string role,
        DateTimeOffset joinedAt,
        string? invitedBy)
    {
        var user = users.GetValueOrDefault(userId);
        var email = user is null ? string.Empty : SystemDocuments.ReadRequiredString(user, "email");
        var name = user is null ? string.Empty : SystemDocuments.ReadRequiredString(user, "name");
        return new ProjectMemberInfo(userId, email, name, role, joinedAt, invitedBy);
    }

    private static ProjectMembership ToMembership(StoredDocument doc) =>
        new(
            doc.Id,
            SystemDocuments.ReadRequiredString(doc, "project_id"),
            SystemDocuments.ReadRequiredString(doc, "user_id"),
            ProjectRoles.ParseAssignable(SystemDocuments.ReadString(doc, "role")),
            SystemDocuments.ReadString(doc, "invited_by"),
            SystemDocuments.ReadTimestamp(doc, "created_at") ?? doc.CreatedAt)
        {
            Grant = SystemDocuments.ReadString(doc, GrantField) is { Length: > 0 } grant ? grant : doc.Id,
        };

    private async ValueTask<SystemStorageError?> EnsureAsync(CreateCollectionRequest request, CancellationToken cancellationToken)
    {
        var outcome = await engine.CreateCollectionAsync(SystemStore.SystemDb, request, cancellationToken);
        return outcome switch
        {
            CollectionDefinition => null,
            CollectionAlreadyExists => null,
            EngineValidationFailure v => new SystemStorageError($"System schema invalid for '{request.Name}': {v.Message}"),
            StorageFailure s => new SystemStorageError($"System storage failed for '{request.Name}': {s.Detail}"),
        };
    }

    private static CreateCollectionRequest MembersDefinition() => new(
        MembersCollection,
        CollectionMode.Schema,
        [
            new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: ProjectsCollection, OnDelete: OnDeleteAction.Cascade),
            PlatformStorage.IsSplit
                ? new FieldDefinition("user_id", FieldType.Text, Required: true)
                : new FieldDefinition("user_id", FieldType.Ref, Required: true, RefCollection: UsersCollection, OnDelete: OnDeleteAction.Cascade),
            new FieldDefinition("role", FieldType.Text, Required: true),
            new FieldDefinition("invited_by", FieldType.Text),
            new FieldDefinition("created_at", FieldType.DateTime, Required: true),
            new FieldDefinition(GrantField, FieldType.Text),
        ],
        [
            new IndexDefinition("project_member_user", ["project_id", "user_id"], Unique: true),
            new IndexDefinition("project_member_by_user", ["user_id", "created_at"]),
        ]);

    private static CreateCollectionRequest InvitesDefinition() => new(
        InvitesCollection,
        CollectionMode.Schema,
        [
            new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: ProjectsCollection, OnDelete: OnDeleteAction.Cascade),
            new FieldDefinition("email", FieldType.Text, Required: true),
            new FieldDefinition("role", FieldType.Text, Required: true),
            new FieldDefinition("token_hash", FieldType.Text, Required: true, Unique: true),
            new FieldDefinition("invited_by", FieldType.Text, Required: true),
            new FieldDefinition("expires_at", FieldType.DateTime, Required: true),
            new FieldDefinition("accepted_at", FieldType.DateTime),
            new FieldDefinition("created_at", FieldType.DateTime, Required: true),
        ],
        [
            new IndexDefinition("project_invite_email", ["project_id", "email"]),
        ]);

    private static FilterNode Eq(string field, string value) => new(FilterOperator.Eq, field, SystemDocuments.ToElement(value));

    private static FilterNode And(params FilterNode[] children) => new(FilterOperator.And, Children: children);

    private static FilterNode Or(params FilterNode[] children) => new(FilterOperator.Or, Children: children);

    private static SystemStorageError Missing(CollectionNotFound nf) =>
        new($"Collection '{nf.Name}' is missing; call InitializeAsync first.");
}
