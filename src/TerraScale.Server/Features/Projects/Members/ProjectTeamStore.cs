using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

public sealed partial class ProjectTeamStore(
    DocumentEngine engine,
    CryptoService crypto,
    TimeProvider timeProvider,
    BillingStore billingStore) : IServerInitializer
{
    public const string MembersCollection = "project_members";

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken) =>
        await InitializeAsync(cancellationToken) switch
        {
            TeamStoreReady => new StartupReady(),
            SystemStorageError failure => new StartupFailed("Project team store", failure.Message),
        };
    public const string InvitesCollection = "project_invites";
    public const int MaxMembers = 250;
    public const int MaxMembershipsPerUser = 500;

    private const string UsersCollection = "users";
    private const string ProjectsCollection = "projects";

    private readonly union UserLookupOutcome(Dictionary<string, StoredDocument>, SystemStorageError);

    public async ValueTask<TeamStoreInitOutcome> InitializeAsync(CancellationToken cancellationToken)
    {
        var members = await EnsureAsync(MembersDefinition(), cancellationToken);
        if (members is { } membersFailure)
        {
            return membersFailure;
        }

        var invites = await EnsureAsync(InvitesDefinition(), cancellationToken);
        if (invites is { } invitesFailure)
        {
            return invitesFailure;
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
            QueryResponse r when r.Items.Count == 1 => ToMembership(r.Items[0]),
            QueryResponse => new ProjectNonMember(projectId, userId),
            CollectionNotFound nf => Missing(nf),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<UserMembershipsOutcome> ListMembershipsForUserAsync(string userId, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            SystemStore.SystemDb,
            MembersCollection,
            new QueryRequest(
                Where: Eq("user_id", userId),
                Sort: [new SortSpec("created_at"), new SortSpec("id")],
                Limit: MaxMembershipsPerUser,
                IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse r => (UserMembershipsOutcome)r.Items.Select(ToMembership).ToArray(),
            CollectionNotFound nf => Missing(nf),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<TeamMembersOutcome> ListMembersAsync(ProjectInfo project, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        var res = await engine.QueryAsync(
            SystemStore.SystemDb,
            MembersCollection,
            new QueryRequest(
                Where: Eq("project_id", project.Id),
                Sort: [new SortSpec("created_at"), new SortSpec("id")],
                Limit: MaxMembers,
                IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse r => await WithUsersAsync(project, r.Items.Select(ToMembership).ToArray(), cancellationToken),
            CollectionNotFound nf => Missing(nf),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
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

    public async ValueTask<DeleteRecordOutcome> RemoveAsync(ProjectMembership membership, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(membership);
        var deleted = await engine.DeleteDocumentAsync(SystemStore.SystemDb, MembersCollection, membership.Id, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => true,
            DocumentNotFound => new SystemNotFound($"User '{membership.UserId}' is not a member of this project."),
            CollectionNotFound nf => Missing(nf),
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

    private async ValueTask<UserLookupOutcome> LoadUsersAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        var values = SystemDocuments.BuildJson(new Dictionary<string, object?> { ["ids"] = ids.Distinct(StringComparer.Ordinal).ToArray() });
        var res = await engine.QueryAsync(
            SystemStore.SystemDb,
            UsersCollection,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.In, "id", values.GetProperty("ids")),
                Limit: MaxMembers + 1,
                IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse r => r.Items.ToDictionary(static doc => doc.Id, StringComparer.Ordinal),
            CollectionNotFound nf => Missing(nf),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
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
            SystemDocuments.ReadTimestamp(doc, "created_at") ?? doc.CreatedAt);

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
            new FieldDefinition("user_id", FieldType.Ref, Required: true, RefCollection: UsersCollection, OnDelete: OnDeleteAction.Cascade),
            new FieldDefinition("role", FieldType.Text, Required: true),
            new FieldDefinition("invited_by", FieldType.Text),
            new FieldDefinition("created_at", FieldType.DateTime, Required: true),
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

    private static SystemStorageError Missing(CollectionNotFound nf) =>
        new($"Collection '{nf.Name}' is missing; call InitializeAsync first.");
}
