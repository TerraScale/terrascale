using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Ui.Runtime;

namespace TerraScale.Hosting;

public delegate CreateCollectionRequest HostingSchemaDefinition(FieldDefinition project);

public sealed class HostingSchema(
    DocumentEngine engine,
    HostingDatabase database,
    IEnumerable<HostingSchemaDefinition>? extraDefinitions = null)
{
    public const string Apps = HostingCollections.Apps;
    public const string Releases = HostingCollections.Releases;
    public const string State = HostingCollections.State;
    public const string Payments = HostingCollections.Payments;
    public const string Users = HostingCollections.Users;
    public const string AuthClients = HostingCollections.AuthClients;
    public const string AuthGrants = HostingCollections.AuthGrants;
    public const string AuthKeys = HostingCollections.AuthKeys;
    public const string AuthLogouts = HostingCollections.AuthLogouts;
    public const string AppSecrets = HostingCollections.AppSecrets;
    public const string AppJobs = HostingCollections.AppJobs;
    public const string AppTicks = HostingCollections.AppTicks;

    public async ValueTask<HostingResult> InitializeAsync(CancellationToken cancellationToken)
    {
        foreach (var request in Definitions())
        {
            var created = await engine.CreateCollectionAsync(database.DatabaseKey, request, cancellationToken);
            var ready = created switch
            {
                CollectionDefinition or CollectionAlreadyExists => true,
                EngineValidationFailure or StorageFailure => false,
            };
            if (!ready)
            {
                return HostingError.Storage();
            }
        }

        return await EnsureFieldAsync(Users, new FieldDefinition("disabled_at", FieldType.Text, MaxLength: 40), cancellationToken)
            && await EnsureIndexAsync(Users, new CreateIndexRequest("hosted_users_app_user", ["app_id", "user_id"]), cancellationToken)
                ? new HostingSuccess()
                : HostingError.Storage();
    }

    private async ValueTask<bool> EnsureFieldAsync(string collection, FieldDefinition field, CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(database.DatabaseKey, collection, cancellationToken);
        var present = existing switch
        {
            CollectionDefinition definition => definition.Fields.Any(candidate => candidate.Name == field.Name),
            CollectionNotFound or StorageFailure => false,
        };
        return present || await engine.AddFieldAsync(database.DatabaseKey, collection, field, cancellationToken) switch
        {
            CollectionDefinition => true,
            CollectionNotFound or EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure or StorageFailure => false,
        };
    }

    private async ValueTask<bool> EnsureIndexAsync(string collection, CreateIndexRequest index, CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(database.DatabaseKey, collection, cancellationToken);
        var present = existing switch
        {
            CollectionDefinition definition => definition.Indexes.Any(candidate => candidate.Name == index.Name),
            CollectionNotFound or StorageFailure => false,
        };
        return present || await engine.CreateIndexAsync(database.DatabaseKey, collection, index, cancellationToken) switch
        {
            CollectionDefinition => true,
            CollectionNotFound or EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure or StorageFailure => false,
        };
    }

    private CreateCollectionRequest[] Definitions()
    {
        var project = database.LinkProjects
            ? new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: "projects", OnDelete: OnDeleteAction.Cascade)
            : new FieldDefinition("project_id", FieldType.Text, Required: true);

        CreateCollectionRequest[] core =
        [
            new CreateCollectionRequest(
                Apps,
                CollectionMode.Schema,
                [
                    project,
                    new FieldDefinition("name", FieldType.Text, Required: true, MinLength: 1, MaxLength: 32),
                    new FieldDefinition("releases", FieldType.Json, Required: true),
                ],
                [new IndexDefinition("hosted_apps_project_name", ["project_id", "name"], Unique: true)]),
            new CreateCollectionRequest(
                Releases,
                CollectionMode.Schema,
                [
                    project,
                    new FieldDefinition("app_id", FieldType.Text, Required: true),
                    new FieldDefinition("component", FieldType.Text, Required: true),
                ],
                [
                    new IndexDefinition("hosted_releases_project", ["project_id"]),
                    new IndexDefinition("hosted_releases_app", ["app_id"]),
                ]),
            new CreateCollectionRequest(
                State,
                CollectionMode.Schema,
                [
                    project,
                    new FieldDefinition("app_id", FieldType.Ref, Required: true, RefCollection: Apps, OnDelete: OnDeleteAction.Cascade),
                    new FieldDefinition("state", FieldType.Json, Required: true),
                ],
                [new IndexDefinition("hosted_state_project", ["project_id"])]),
            new CreateCollectionRequest(
                Payments,
                CollectionMode.Schema,
                [
                    project,
                    new FieldDefinition("app_id", FieldType.Ref, Required: true, RefCollection: Apps, OnDelete: OnDeleteAction.Cascade),
                    new FieldDefinition("payment", FieldType.Json, Required: true),
                ],
                [new IndexDefinition("hosted_payments_project", ["project_id"])]),
            new CreateCollectionRequest(
                Users,
                CollectionMode.Schema,
                [
                    project,
                    new FieldDefinition("app_id", FieldType.Ref, Required: true, RefCollection: Apps, OnDelete: OnDeleteAction.Cascade),
                    new FieldDefinition("user_id", FieldType.Text, Required: true, MinLength: 32, MaxLength: 32),
                    new FieldDefinition("email", FieldType.Text, Required: true, MaxLength: 254),
                    new FieldDefinition("password_hash", FieldType.Text, Required: true),
                    new FieldDefinition("sessions", FieldType.Json, Required: true),
                ],
                [
                    new IndexDefinition("hosted_users_project", ["project_id"]),
                    new IndexDefinition("hosted_users_app", ["app_id"]),
                ]),
            new CreateCollectionRequest(
                AuthClients,
                CollectionMode.Schema,
                [
                    project,
                    new FieldDefinition("app_id", FieldType.Ref, Required: true, RefCollection: Apps, OnDelete: OnDeleteAction.Cascade),
                    new FieldDefinition("name", FieldType.Text, Required: true, MinLength: 1, MaxLength: 80),
                    new FieldDefinition("client", FieldType.Json, Required: true),
                ],
                [
                    new IndexDefinition("hosted_auth_clients_project", ["project_id"]),
                    new IndexDefinition("hosted_auth_clients_app", ["app_id"]),
                ]),
            new CreateCollectionRequest(
                AuthGrants,
                CollectionMode.Schema,
                [
                    project,
                    new FieldDefinition("app_id", FieldType.Ref, Required: true, RefCollection: Apps, OnDelete: OnDeleteAction.Cascade),
                    new FieldDefinition("client_id", FieldType.Ref, Required: true, RefCollection: AuthClients, OnDelete: OnDeleteAction.Cascade),
                    new FieldDefinition("user_id", FieldType.Text, Required: true, MinLength: 32, MaxLength: 32),
                    new FieldDefinition("state", FieldType.Text, Required: true, MaxLength: 16),
                    new FieldDefinition("expires_at", FieldType.Whole, Required: true),
                    new FieldDefinition("grant", FieldType.Json, Required: true),
                ],
                [
                    new IndexDefinition("hosted_auth_grants_project", ["project_id"]),
                    new IndexDefinition("hosted_auth_grants_app_user", ["app_id", "user_id"]),
                    new IndexDefinition("hosted_auth_grants_client", ["client_id"]),
                    new IndexDefinition("hosted_auth_grants_expiry", ["expires_at"]),
                ]),
            new CreateCollectionRequest(
                AuthKeys,
                CollectionMode.Schema,
                [
                    project,
                    new FieldDefinition("app_id", FieldType.Ref, Required: true, RefCollection: Apps, OnDelete: OnDeleteAction.Cascade),
                    new FieldDefinition("generation", FieldType.Whole, Required: true),
                    new FieldDefinition("rotated_at", FieldType.Whole, Required: true),
                    new FieldDefinition("overlap_until", FieldType.Whole),
                ],
                [
                    new IndexDefinition("hosted_auth_keys_project", ["project_id"]),
                    new IndexDefinition("hosted_auth_keys_app", ["app_id"]),
                ]),
            new CreateCollectionRequest(
                AuthLogouts,
                CollectionMode.Schema,
                [
                    project,
                    new FieldDefinition("app_id", FieldType.Ref, Required: true, RefCollection: Apps, OnDelete: OnDeleteAction.Cascade),
                    new FieldDefinition("app_name", FieldType.Text, Required: true, MaxLength: 64),
                    new FieldDefinition("client_id", FieldType.Ref, Required: true, RefCollection: AuthClients, OnDelete: OnDeleteAction.Cascade),
                    new FieldDefinition("user_id", FieldType.Text, Required: true, MinLength: 32, MaxLength: 32),
                    new FieldDefinition("sid", FieldType.Text, Required: true, MinLength: 32, MaxLength: 32),
                    new FieldDefinition("attempts", FieldType.Whole, Required: true),
                    new FieldDefinition("due_at", FieldType.Whole, Required: true),
                ],
                [
                    new IndexDefinition("hosted_auth_logouts_project", ["project_id"]),
                    new IndexDefinition("hosted_auth_logouts_due", ["due_at"]),
                ]),
        ];
        if (extraDefinitions is null)
        {
            return core;
        }

        List<CreateCollectionRequest> all = [.. core];
        foreach (var factory in extraDefinitions)
        {
            if (factory is not null)
            {
                all.Add(factory(project));
            }
        }

        return [.. all];
    }
}
