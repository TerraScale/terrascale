using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Databases;

public sealed class DeleteDatabaseActionEndpoint(RequestAuth auth, SystemStore systemStore, DocumentEngine engine)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/app/_/databases/{database}");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var database = WebSession.RouteValue(HttpContext, "database");
        return DatabasesHelper.RunAsync(
            auth,
            systemStore,
            HttpContext,
            (scope, _) => DeleteAsync(scope.Project, database, cancellationToken),
            cancellationToken);
    }

    private async ValueTask<IResult> DeleteAsync(ProjectInfo project, string database, CancellationToken cancellationToken)
    {
        var outcome = await systemStore.DeleteDatabaseAsync(project.Id, database, cancellationToken);
        return outcome switch
        {
            bool => await DatabasesHelper.RenderAsync(
                systemStore,
                engine,
                project,
                string.Empty,
                string.Empty,
                string.Empty,
                DatabasesToast.Ok($"Database '{database}' deleted."),
                cancellationToken),
            SystemNotFound notFound => DatabasesHelper.Fail(notFound.Message),
            SystemStorageError error => DatabasesHelper.Fail(error.Message),
        };
    }
}
