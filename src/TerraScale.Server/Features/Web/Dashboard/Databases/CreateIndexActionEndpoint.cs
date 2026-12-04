using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Databases;

public sealed class CreateIndexActionEndpoint(RequestAuth auth, SystemStore systemStore, DocumentEngine engine)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/app/_/databases/{database}/collections/{collection}/indexes");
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
            (scope, database, signals) => CreateAsync(scope.Project, database, collection, signals, cancellationToken),
            cancellationToken);
    }

    private async ValueTask<IResult> CreateAsync(
        ProjectInfo project,
        DatabaseInfo database,
        string collection,
        JsonElement signals,
        CancellationToken cancellationToken)
    {
        var draft = DatabasesHelper.ParseIndex(
            WebSignals.GetString(signals, "aiName"),
            WebSignals.GetString(signals, "aiFields"),
            WebSignals.GetBool(signals, "aiUnique"));
        return draft switch
        {
            IndexDefinition index => await SubmitAsync(project, database, collection, index, cancellationToken),
            DatabasesFormError error => DatabasesHelper.Fail(error.Message),
        };
    }

    private async ValueTask<IResult> SubmitAsync(
        ProjectInfo project,
        DatabaseInfo database,
        string collection,
        IndexDefinition index,
        CancellationToken cancellationToken)
    {
        var outcome = await engine.CreateIndexAsync(
            SystemStore.ProjectDbKey(project.Id, database.Name),
            collection,
            new CreateIndexRequest(index.Name, index.Fields, index.Unique),
            cancellationToken);
        return outcome switch
        {
            CollectionDefinition updated => await DatabasesHelper.RenderAsync(
                systemStore,
                engine,
                project,
                database.Name,
                updated.Name,
                DatabasesHelper.ClearAddIndex,
                DatabasesToast.Ok($"Index '{index.Name}' created on '{updated.Name}'."),
                cancellationToken),
            CollectionNotFound notFound => DatabasesHelper.Fail($"Collection '{notFound.Name}' not found."),
            EngineValidationFailure validation => DatabasesHelper.Fail(validation.Message),
            UniqueConstraintFailure unique => DatabasesHelper.Fail(unique.Detail),
            ForeignKeyFailure foreignKey => DatabasesHelper.Fail(foreignKey.Detail),
            StorageFailure failure => DatabasesHelper.Fail(failure.Detail),
        };
    }
}
