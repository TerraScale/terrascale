using TerraScale.Engine;
using TerraScale.Engine.Schema;

namespace TerraScale.Hosting;

public sealed class HostingSchema(DocumentEngine engine, HostingDatabase database)
{
    public const string Apps = "hosted_apps";
    public const string Releases = "hosted_releases";
    public const string State = "hosted_state";
    public const string Payments = "hosted_payments";
    public const string Users = "hosted_users";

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

        return new HostingSuccess();
    }

    private CreateCollectionRequest[] Definitions()
    {
        var project = database.LinkProjects
            ? new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: "projects", OnDelete: OnDeleteAction.Cascade)
            : new FieldDefinition("project_id", FieldType.Text, Required: true);

        return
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
        ];
    }
}
