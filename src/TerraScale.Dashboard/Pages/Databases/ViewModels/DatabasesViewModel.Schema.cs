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

    public static async ValueTask<DatabaseCommandOutcome> AddFieldAsync(
        TerraScaleClient sdk,
        string projectId,
        AddFieldInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (!IsValidTarget(input.Database, input.Collection))
        {
            return InvalidTarget();
        }

        return SchemaForms.Field(input.Form) switch
        {
            FieldDefinition field => AddedField(
                await sdk.Database(projectId, input.Database).Collection(input.Collection).AddFieldAsync(field, cancellationToken),
                input.Database,
                field),
            SchemaInputInvalid invalid => new DatabaseValidationFailed(invalid.Message),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> DropFieldAsync(
        TerraScaleClient sdk,
        string projectId,
        DropFieldInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (!IsValidTarget(input.Database, input.Collection))
        {
            return InvalidTarget();
        }

        if (!SchemaForms.IsFieldName(input.Field))
        {
            return new DatabaseValidationFailed("Choose a field to drop.");
        }

        return await sdk.Database(projectId, input.Database).DropFieldAsync(input.Collection, input.Field, cancellationToken) switch
        {
            CollectionDefinition updated => new DatabaseMutated(
                input.Database,
                "Field dropped",
                $"{updated.Name}.{input.Field} was removed; {updated.Fields.Count} fields remain."),
            ApiFailure failure => new DatabaseApiFailed(input.Database, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> AddRelationAsync(
        TerraScaleClient sdk,
        string projectId,
        AddRelationInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (!IsValidTarget(input.Database, input.Collection))
        {
            return InvalidTarget();
        }

        var targetField = input.TargetField is { Length: > 0 } chosen ? chosen : "id";
        if (!SchemaForms.IsName(input.Name) || !SchemaForms.IsName(input.Target))
        {
            return new DatabaseValidationFailed("Relations need a lowercase name and a target collection.");
        }

        if (!FieldPaths.IsValid(input.LocalField) || !FieldPaths.IsValid(targetField))
        {
            return new DatabaseValidationFailed($"Relations need a valid local field and target field. {FieldPaths.Rule}");
        }

        return await sdk.Database(projectId, input.Database).AddRelationAsync(input.Collection, input.Name, input.Target, input.LocalField, targetField, input.Many, cancellationToken) switch
        {
            CollectionDefinition => new DatabaseMutated(
                input.Database,
                "Relation added",
                $"{input.Collection}.{input.Name}: {input.LocalField} → {input.Target}.{targetField}. Use include={input.Name} in the Explorer.",
                DatabasesRoutes.RelationFormId),
            ApiFailure failure => new DatabaseApiFailed(input.Database, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> DropRelationAsync(
        TerraScaleClient sdk,
        string projectId,
        DropRelationInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (!IsValidTarget(input.Database, input.Collection))
        {
            return InvalidTarget();
        }

        if (!SchemaForms.IsName(input.Relation))
        {
            return new DatabaseValidationFailed("Choose a relation to drop.");
        }

        return await sdk.Database(projectId, input.Database).DropRelationAsync(input.Collection, input.Relation, cancellationToken) switch
        {
            CollectionDefinition updated => new DatabaseMutated(
                input.Database,
                "Relation dropped",
                $"{updated.Name}.{input.Relation} was removed."),
            ApiFailure failure => new DatabaseApiFailed(input.Database, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> CreateIndexAsync(
        TerraScaleClient sdk,
        string projectId,
        CreateIndexInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (!IsValidTarget(input.Database, input.Collection))
        {
            return InvalidTarget();
        }

        var fields = SchemaForms.List(input.FieldsRaw);
        if (!SchemaForms.IsName(input.Name) || fields.Count == 0 || !fields.All(FieldPaths.IsValid))
        {
            return new DatabaseValidationFailed($"Indexes need a lowercase name and at least one field path. {FieldPaths.Rule}");
        }

        return await sdk.Database(projectId, input.Database).Collection(input.Collection).CreateIndexAsync(input.Name, fields, input.Unique, cancellationToken) switch
        {
            CollectionDefinition => new DatabaseMutated(
                input.Database,
                "Index created",
                $"{input.Collection}.{input.Name} on {string.Join(", ", fields)}.",
                DatabasesRoutes.IndexFormId),
            ApiFailure failure => new DatabaseApiFailed(input.Database, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> DropIndexAsync(
        TerraScaleClient sdk,
        string projectId,
        DropIndexInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (!IsValidTarget(input.Database, input.Collection))
        {
            return InvalidTarget();
        }

        if (input.Index.Length == 0)
        {
            return new DatabaseValidationFailed("Choose an index to drop.");
        }

        return await sdk.Database(projectId, input.Database).Collection(input.Collection).DropIndexAsync(input.Index, cancellationToken) switch
        {
            DeletedResponse => new DatabaseMutated(input.Database, "Index dropped", $"{input.Collection}.{input.Index} was removed."),
            ApiFailure failure => new DatabaseApiFailed(input.Database, failure),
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

    private static DatabaseCommandOutcome AddedField(AddFieldOutcome outcome, string database, FieldDefinition field) => outcome switch
    {
        CollectionDefinition updated => new DatabaseMutated(
            database,
            "Field added",
            $"{updated.Name}.{field.Name} ({field.Type}): {StorageText.Constraints(field)}.",
            DatabasesRoutes.FieldFormId),
        ApiFailure failure => new DatabaseApiFailed(database, failure),
    };

    private static bool IsValidTarget(string database, string collection) =>
        database.Length > 0 && SchemaForms.IsName(collection);

    private static DatabaseValidationFailed InvalidTarget() =>
        new("Choose a database and a collection name that starts with a lowercase letter.");
}
