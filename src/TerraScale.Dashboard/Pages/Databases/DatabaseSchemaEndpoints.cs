using TerraScale.Dashboard.Pages.Projects;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Databases;

public abstract class DatabaseSchemaEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => DatabasesView.Key;

    protected override ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        var database = form[DatabasesView.DatabaseField];
        var collection = form["collection"];
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return ValueTask.FromResult(NeedProject());
        }

        if (database.Length == 0 || !SchemaForms.IsName(collection))
        {
            return ValueTask.FromResult(WorkspaceResponses.Invalid("Choose a database and a collection name that starts with a lowercase letter."));
        }

        var render = DatabasesView.For(scope, database, timeProvider);
        return ChangeAsync(scope.Client.Database(projectId, database), collection, form, render, cancellationToken);
    }

    protected abstract ValueTask<DatastarResponse> ChangeAsync(
        DatabaseClient database,
        string collection,
        DashboardForm form,
        WorkspaceRender render,
        CancellationToken cancellationToken);
}

public sealed class CollectionCreateEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : DatabaseSchemaEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "collections/create";

    protected override async ValueTask<DatastarResponse> ChangeAsync(
        DatabaseClient database,
        string collection,
        DashboardForm form,
        WorkspaceRender render,
        CancellationToken cancellationToken)
    {
        var input = SchemaForms.Collection(form);
        return input switch
        {
            CollectionSchemaBuilder schema => Created(await database.CreateCollectionAsync(collection, schema, cancellationToken), render),
            SchemaInputInvalid invalid => WorkspaceResponses.Invalid(invalid.Message),
        };
    }

    private static DatastarResponse Created(CreateCollectionOutcome outcome, WorkspaceRender render) => outcome switch
    {
        CollectionDefinition created => WorkspaceResponses.Success(
            "Collection created",
            $"{created.Name} ({StorageText.ModeLabel(created.Mode)}) with {created.Fields.Count} fields.",
            render,
            DatabasesView.CollectionFormId),
        ApiFailure failure => WorkspaceResponses.Failure(failure, render),
    };
}

public sealed class CollectionDropEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : DatabaseSchemaEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "collections/drop";

    protected override async ValueTask<DatastarResponse> ChangeAsync(
        DatabaseClient database,
        string collection,
        DashboardForm form,
        WorkspaceRender render,
        CancellationToken cancellationToken)
    {
        var dropped = await database.Collection(collection).DropAsync(cancellationToken);
        return dropped switch
        {
            DeletedResponse => WorkspaceResponses.Success("Collection dropped", $"{collection} and its documents were removed.", render),
            ApiFailure failure => WorkspaceResponses.Failure(failure, render),
        };
    }
}

public sealed class FieldAddEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : DatabaseSchemaEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "fields/add";

    protected override async ValueTask<DatastarResponse> ChangeAsync(
        DatabaseClient database,
        string collection,
        DashboardForm form,
        WorkspaceRender render,
        CancellationToken cancellationToken)
    {
        var input = SchemaForms.Field(form);
        return input switch
        {
            FieldDefinition field => Added(await database.Collection(collection).AddFieldAsync(field, cancellationToken), field, render),
            SchemaInputInvalid invalid => WorkspaceResponses.Invalid(invalid.Message),
        };
    }

    private static DatastarResponse Added(AddFieldOutcome outcome, FieldDefinition field, WorkspaceRender render) => outcome switch
    {
        CollectionDefinition updated => WorkspaceResponses.Success("Field added", $"{updated.Name}.{field.Name} ({field.Type}): {StorageText.Constraints(field)}.", render, DatabasesView.FieldFormId),
        ApiFailure failure => WorkspaceResponses.Failure(failure, render),
    };
}

public sealed class RelationAddEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : DatabaseSchemaEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "relations/add";

    protected override async ValueTask<DatastarResponse> ChangeAsync(
        DatabaseClient database,
        string collection,
        DashboardForm form,
        WorkspaceRender render,
        CancellationToken cancellationToken)
    {
        var name = form["name"];
        var target = form["target"];
        var localField = form["localField"];
        var targetField = form["targetField"] is { Length: > 0 } chosen ? chosen : "id";
        if (!SchemaForms.IsName(name) || !SchemaForms.IsName(target) || !SchemaForms.IsFieldName(localField) || !SchemaForms.IsFieldName(targetField))
        {
            return WorkspaceResponses.Invalid("Relations need a name, a target collection, a local field and a target field.");
        }

        var added = await database.AddRelationAsync(collection, name, target, localField, targetField, SchemaForms.Flag(form, "many"), cancellationToken);
        return added switch
        {
            CollectionDefinition => WorkspaceResponses.Success("Relation added", $"{collection}.{name}: {localField} → {target}.{targetField}. Use include={name} in the Explorer.", render, DatabasesView.RelationFormId),
            ApiFailure failure => WorkspaceResponses.Failure(failure, render),
        };
    }
}

public sealed class IndexCreateEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : DatabaseSchemaEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "indexes/create";

    protected override async ValueTask<DatastarResponse> ChangeAsync(
        DatabaseClient database,
        string collection,
        DashboardForm form,
        WorkspaceRender render,
        CancellationToken cancellationToken)
    {
        var name = form["name"];
        var fields = SchemaForms.List(form["fields"]);
        if (!SchemaForms.IsName(name) || fields.Count == 0 || !fields.All(SchemaForms.IsFieldName))
        {
            return WorkspaceResponses.Invalid("Indexes need a lowercase name and at least one field.");
        }

        var created = await database.Collection(collection).CreateIndexAsync(name, fields, SchemaForms.Flag(form, "unique"), cancellationToken);
        return created switch
        {
            CollectionDefinition => WorkspaceResponses.Success("Index created", $"{collection}.{name} on {string.Join(", ", fields)}.", render, DatabasesView.IndexFormId),
            ApiFailure failure => WorkspaceResponses.Failure(failure, render),
        };
    }
}

public sealed class IndexDropEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : DatabaseSchemaEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "indexes/drop";

    protected override async ValueTask<DatastarResponse> ChangeAsync(
        DatabaseClient database,
        string collection,
        DashboardForm form,
        WorkspaceRender render,
        CancellationToken cancellationToken)
    {
        var index = form["index"];
        if (index.Length == 0)
        {
            return WorkspaceResponses.Invalid("Choose an index to drop.");
        }

        var dropped = await database.Collection(collection).DropIndexAsync(index, cancellationToken);
        return dropped switch
        {
            DeletedResponse => WorkspaceResponses.Success("Index dropped", $"{collection}.{index} was removed.", render),
            ApiFailure failure => WorkspaceResponses.Failure(failure, render),
        };
    }
}

public sealed class FieldDropEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : DatabaseSchemaEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "fields/drop";

    protected override async ValueTask<DatastarResponse> ChangeAsync(
        DatabaseClient database,
        string collection,
        DashboardForm form,
        WorkspaceRender render,
        CancellationToken cancellationToken)
    {
        var field = form["field"];
        if (!SchemaForms.IsFieldName(field))
        {
            return WorkspaceResponses.Invalid("Choose a field to drop.");
        }

        var dropped = await database.DropFieldAsync(collection, field, cancellationToken);
        return dropped switch
        {
            CollectionDefinition updated => WorkspaceResponses.Success("Field dropped", $"{updated.Name}.{field} was removed; {updated.Fields.Count} fields remain.", render),
            ApiFailure failure => WorkspaceResponses.Failure(failure, render),
        };
    }
}

public sealed class RelationDropEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : DatabaseSchemaEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "relations/drop";

    protected override async ValueTask<DatastarResponse> ChangeAsync(
        DatabaseClient database,
        string collection,
        DashboardForm form,
        WorkspaceRender render,
        CancellationToken cancellationToken)
    {
        var relation = form["relation"];
        if (!SchemaForms.IsName(relation))
        {
            return WorkspaceResponses.Invalid("Choose a relation to drop.");
        }

        var dropped = await database.DropRelationAsync(collection, relation, cancellationToken);
        return dropped switch
        {
            CollectionDefinition updated => WorkspaceResponses.Success("Relation dropped", $"{updated.Name}.{relation} was removed.", render),
            ApiFailure failure => WorkspaceResponses.Failure(failure, render),
        };
    }
}
