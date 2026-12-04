using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Databases;

public sealed class CreateCollectionActionEndpoint(RequestAuth auth, SystemStore systemStore, DocumentEngine engine)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/app/_/databases/{database}/collections");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        DatabasesHelper.RunDatabaseAsync(
            auth,
            systemStore,
            HttpContext,
            (scope, database, signals) => CreateAsync(scope.Project, database, signals, cancellationToken),
            cancellationToken);

    private async ValueTask<IResult> CreateAsync(
        ProjectInfo project,
        DatabaseInfo database,
        JsonElement signals,
        CancellationToken cancellationToken)
    {
        var name = WebSignals.GetString(signals, "colName");
        if (name.Length == 0)
        {
            return DatabasesHelper.Fail("Enter a collection name.");
        }

        var modeText = WebSignals.GetString(signals, "colMode");
        if (DatabasesHelper.ParseMode(modeText) is not { } mode)
        {
            return DatabasesHelper.Fail($"Unknown collection mode '{modeText}'.");
        }

        var fields = DatabasesHelper.ParseFieldDrafts(signals);
        var indexes = DatabasesHelper.ParseIndexDrafts(signals);
        return fields switch
        {
            IReadOnlyList<FieldDefinition> fieldList => indexes switch
            {
                IReadOnlyList<IndexDefinition> indexList => await SubmitAsync(
                    project,
                    database,
                    new CreateCollectionRequest(name, mode, fieldList, indexList),
                    cancellationToken),
                DatabasesFormError error => DatabasesHelper.Fail(error.Message),
            },
            DatabasesFormError error => DatabasesHelper.Fail(error.Message),
        };
    }

    private async ValueTask<IResult> SubmitAsync(
        ProjectInfo project,
        DatabaseInfo database,
        CreateCollectionRequest request,
        CancellationToken cancellationToken)
    {
        var outcome = await engine.CreateCollectionAsync(SystemStore.ProjectDbKey(project.Id, database.Name), request, cancellationToken);
        return outcome switch
        {
            CollectionDefinition created => await DatabasesHelper.RenderAsync(
                systemStore,
                engine,
                project,
                database.Name,
                created.Name,
                DatabasesHelper.ClearCreateCollection,
                DatabasesToast.Ok($"Collection '{created.Name}' created."),
                cancellationToken),
            CollectionAlreadyExists exists => DatabasesHelper.Fail($"Collection '{exists.Name}' already exists."),
            EngineValidationFailure validation => DatabasesHelper.Fail(validation.Message),
            StorageFailure failure => DatabasesHelper.Fail(failure.Detail),
        };
    }
}
