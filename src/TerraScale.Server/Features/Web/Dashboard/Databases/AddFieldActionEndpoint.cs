using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Databases;

public sealed class AddFieldActionEndpoint(RequestAuth auth, SystemStore systemStore, DocumentEngine engine)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/app/_/databases/{database}/collections/{collection}/fields");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var collection = WebSession.RouteValue(HttpContext, "collection");
        return DatabasesHelper.RunDatabaseAsync(
            auth,
            systemStore,
            HttpContext,
            (scope, database, signals) => AddAsync(scope.Project, database, collection, signals, cancellationToken),
            cancellationToken);
    }

    private async ValueTask<IResult> AddAsync(
        ProjectInfo project,
        DatabaseInfo database,
        string collection,
        JsonElement signals,
        CancellationToken cancellationToken)
    {
        var draft = DatabasesHelper.ParseField(
            WebSignals.GetString(signals, "afName"),
            WebSignals.GetString(signals, "afType"),
            WebSignals.GetBool(signals, "afRequired"),
            WebSignals.GetBool(signals, "afUnique"),
            WebSignals.GetBool(signals, "afSearchable"),
            WebSignals.GetString(signals, "afRefCollection"),
            WebSignals.GetString(signals, "afOnDelete"),
            WebSignals.GetRawString(signals, "afDefault"));
        return draft switch
        {
            FieldDefinition field => await SubmitAsync(project, database, collection, field, cancellationToken),
            DatabasesFormError error => DatabasesHelper.Fail(error.Message),
        };
    }

    private async ValueTask<IResult> SubmitAsync(
        ProjectInfo project,
        DatabaseInfo database,
        string collection,
        FieldDefinition field,
        CancellationToken cancellationToken)
    {
        var outcome = await engine.AddFieldAsync(SystemStore.ProjectDbKey(project.Id, database.Name), collection, field, cancellationToken);
        return outcome switch
        {
            CollectionDefinition updated => await DatabasesHelper.RenderAsync(
                systemStore,
                engine,
                project,
                database.Name,
                updated.Name,
                DatabasesHelper.ClearAddField,
                DatabasesToast.Ok($"Field '{field.Name}' added to '{updated.Name}'."),
                cancellationToken),
            CollectionNotFound notFound => DatabasesHelper.Fail($"Collection '{notFound.Name}' not found."),
            EngineValidationFailure validation => DatabasesHelper.Fail(validation.Message),
            UniqueConstraintFailure unique => DatabasesHelper.Fail(unique.Detail),
            ForeignKeyFailure foreignKey => DatabasesHelper.Fail(foreignKey.Detail),
            StorageFailure failure => DatabasesHelper.Fail(failure.Detail),
        };
    }
}
