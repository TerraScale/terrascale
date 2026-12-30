using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Identity;

internal sealed class AppMembershipSchema(DocumentEngine engine, HostingDatabase database) : IServerInitializer
{
    public int Order => 20;

    public async ValueTask<StartupOutcome> InitializeServerAsync(CancellationToken cancellationToken)
    {
        var collection = await engine.GetCollectionAsync(database.DatabaseKey, HostingSchema.Users, cancellationToken);
        if (collection is CollectionDefinition users && users.Fields.Any(static field => field.Name == "tenant_id"))
        {
            return new StartupReady();
        }

        return await engine.AddFieldAsync(database.DatabaseKey, HostingSchema.Users,
            new FieldDefinition("tenant_id", FieldType.Text, MaxLength: 128), cancellationToken) switch
        {
            CollectionDefinition => new StartupReady(),
            CollectionNotFound or EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure or StorageFailure =>
                new StartupFailed("App membership", "Could not add the tenant field to hosted users."),
        };
    }
}
