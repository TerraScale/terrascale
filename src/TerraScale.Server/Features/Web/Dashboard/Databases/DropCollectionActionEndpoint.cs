using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Databases;

public sealed class DropCollectionActionEndpoint(RequestAuth auth, SystemStore systemStore, DocumentEngine engine)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/app/_/databases/{database}/collections/{collection}");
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
            (scope, database, _) => DropAsync(scope.Project, database, collection, cancellationToken),
            cancellationToken);
    }

    private async ValueTask<IResult> DropAsync(
        ProjectInfo project,
        DatabaseInfo database,
        string collection,
        CancellationToken cancellationToken)
    {
        var outcome = await engine.DropCollectionAsync(SystemStore.ProjectDbKey(project.Id, database.Name), collection, cancellationToken);
        return outcome switch
        {
            CollectionDeleted deleted => await DatabasesHelper.RenderAsync(
                systemStore,
                engine,
                project,
                database.Name,
                string.Empty,
                string.Empty,
                DatabasesToast.Ok($"Collection '{deleted.Name}' dropped."),
                cancellationToken),
            CollectionNotFound notFound => DatabasesHelper.Fail($"Collection '{notFound.Name}' not found."),
            ForeignKeyFailure foreignKey => DatabasesHelper.Fail(foreignKey.Detail),
            StorageFailure failure => DatabasesHelper.Fail(failure.Detail),
        };
    }
}
