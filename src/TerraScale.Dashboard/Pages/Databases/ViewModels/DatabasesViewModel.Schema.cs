using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.ViewModels;

public sealed partial class DatabasesViewModel
{
    public static async ValueTask<DatabaseCommandOutcome> CreateCollectionAsync(
        TerraScaleClient sdk,
        string projectId,
        CreateCollectionInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (!IsValidTarget(input.Database, input.Collection))
        {
            return InvalidTarget();
        }

        return SchemaForms.Collection(input.Form) switch
        {
            CollectionSchemaBuilder schema => CreatedCollection(
                await sdk.Database(projectId, input.Database).CreateCollectionAsync(input.Collection, schema, cancellationToken),
                input.Database),
            SchemaInputInvalid invalid => new DatabaseValidationFailed(invalid.Message),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> DropCollectionAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string collection,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(collection);
        if (!IsValidTarget(database, collection))
        {
            return InvalidTarget();
        }

        return await sdk.Database(projectId, database).Collection(collection).DropAsync(cancellationToken) switch
        {
            DeletedResponse => new DatabaseMutated(database, "Collection dropped", $"{collection} and its documents were removed."),
            ApiFailure failure => new DatabaseApiFailed(database, failure),
        };
    }

    private static DatabaseCommandOutcome CreatedCollection(CreateCollectionOutcome outcome, string database) => outcome switch
    {
        CollectionDefinition created => new DatabaseMutated(
            database,
            "Collection created",
            $"{created.Name} ({StorageText.ModeLabel(created.Mode)}) with {created.Fields.Count} fields.",
            DatabasesRoutes.CollectionFormId),
        ApiFailure failure => new DatabaseApiFailed(database, failure),
    };

    private static bool IsValidTarget(string database, string collection) =>
        database.Length > 0 && SchemaForms.IsName(collection);

    private static DatabaseValidationFailed InvalidTarget() =>
        new("Choose a database and a collection name that starts with a lowercase letter.");
}
