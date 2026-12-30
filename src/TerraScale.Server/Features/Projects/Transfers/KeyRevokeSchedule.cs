using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Transfers;

public sealed class KeyRevokeSchedule(DocumentEngine engine) : IServerInitializer
{
    public const string Collection = "scheduled_key_revokes";

    public static string IdOf(string keyId) => "skr_" + keyId;

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        var outcome = await engine.CreateCollectionAsync(
            SystemStore.SystemDb,
            new CreateCollectionRequest(
                Collection,
                CollectionMode.Schema,
                [
                    new FieldDefinition("project_id", FieldType.Text, Required: true),
                    new FieldDefinition("key_id", FieldType.Text, Required: true, Unique: true),
                    new FieldDefinition("transfer_id", FieldType.Text, Required: true),
                    new FieldDefinition("scheduled_by", FieldType.Text, Required: true),
                    new FieldDefinition("revoke_at", FieldType.DateTime, Required: true),
                    new FieldDefinition("created_at", FieldType.DateTime, Required: true),
                ],
                [new IndexDefinition("key_revoke_due", ["revoke_at"])]),
            cancellationToken);
        return outcome switch
        {
            CollectionDefinition => new StartupReady(),
            CollectionAlreadyExists => new StartupReady(),
            EngineValidationFailure v => new StartupFailed("Scheduled key revokes", v.Message),
            StorageFailure s => new StartupFailed("Scheduled key revokes", s.Detail),
        };
    }
}
