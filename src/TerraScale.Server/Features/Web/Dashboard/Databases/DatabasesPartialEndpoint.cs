using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Databases;

public sealed class DatabasesPartialEndpoint(RequestAuth auth, SystemStore systemStore, DocumentEngine engine) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/app/_/databases");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var database = WebSession.QueryValue(HttpContext, "database");
        var collection = WebSession.QueryValue(HttpContext, "collection");
        return DatabasesHelper.RunAsync(
            auth,
            systemStore,
            HttpContext,
            (scope, _) => DatabasesHelper.RenderAsync(
                systemStore,
                engine,
                scope.Project,
                database,
                collection,
                string.Empty,
                null,
                cancellationToken),
            cancellationToken);
    }
}
