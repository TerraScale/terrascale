using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Databases;

public sealed class DropIndexActionEndpoint(RequestAuth auth, SystemStore systemStore, DocumentEngine engine)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/app/_/databases/{database}/collections/{collection}/indexes/{index}");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var collection = WebSession.RouteValue(HttpContext, "collection");
        var index = WebSession.RouteValue(HttpContext, "index");
        return DatabasesHelper.RunDatabaseAsync(
            auth,
            systemStore,
            HttpContext,
            (scope, database, _) => DropAsync(scope.Project, database, collection, index, cancellationToken),
            cancellationToken);
    }

    private async ValueTask<IResult> DropAsync(
        ProjectInfo project,
        DatabaseInfo database,
        string collection,
        string index,
        CancellationToken cancellationToken)
    {
        var outcome = await engine.DropIndexAsync(SystemStore.ProjectDbKey(project.Id, database.Name), collection, index, cancellationToken);
        return outcome switch
        {
            IndexDeleted deleted => await DatabasesHelper.RenderAsync(
                systemStore,
                engine,
                project,
                database.Name,
                deleted.Collection,
                string.Empty,
                DatabasesToast.Ok($"Index '{deleted.Name}' dropped from '{deleted.Collection}'."),
                cancellationToken),
            CollectionNotFound notFound => DatabasesHelper.Fail($"Collection '{notFound.Name}' not found."),
            EngineValidationFailure validation => DatabasesHelper.Fail(validation.Message),
            StorageFailure failure => DatabasesHelper.Fail(failure.Detail),
        };
    }
}
