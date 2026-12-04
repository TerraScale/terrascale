using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Databases;

public sealed class CreateDatabaseActionEndpoint(RequestAuth auth, SystemStore systemStore, DocumentEngine engine)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/app/_/databases");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        DatabasesHelper.RunAsync(
            auth,
            systemStore,
            HttpContext,
            (scope, signals) => CreateAsync(scope.Project, WebSignals.GetString(signals, "newDbName"), cancellationToken),
            cancellationToken);

    private async ValueTask<IResult> CreateAsync(ProjectInfo project, string name, CancellationToken cancellationToken)
    {
        if (name.Length == 0)
        {
            return DatabasesHelper.Fail("Enter a database name.");
        }

        var outcome = await systemStore.CreateDatabaseAsync(project.Id, name, cancellationToken);
        return outcome switch
        {
            DatabaseInfo database => await DatabasesHelper.RenderAsync(
                systemStore,
                engine,
                project,
                database.Name,
                string.Empty,
                DatabasesHelper.ClearNewDatabase,
                DatabasesToast.Ok($"Database '{database.Name}' created."),
                cancellationToken),
            SystemConflict conflict => DatabasesHelper.Fail(conflict.Message),
            SystemValidation validation => DatabasesHelper.Fail(validation.Message),
            SystemStorageError error => DatabasesHelper.Fail(error.Message),
        };
    }
}
