using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Explorer;

public sealed class ExplorerPartialEndpoint(RequestAuth auth, SystemStore systemStore, DocumentEngine engine)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/app/_/explorer");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var session = await WebSession.ResolveUserAsync(auth, HttpContext, cancellationToken);
        return session switch
        {
            AuthenticatedUser user => await ResolveProjectAsync(user, cancellationToken),
            UnauthorizedCaller => ExplorerHelper.LoginRedirect(),
            null => ExplorerHelper.LoginRedirect(),
        };
    }

    private async ValueTask<IResult> ResolveProjectAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var requested = WebSession.QueryValue(HttpContext, "projectId");
        if (requested.Length > 0)
        {
            return await AuthorizeAsync(requested, cancellationToken);
        }

        var projects = await systemStore.ListProjectsAsync(user.UserId, cancellationToken);
        return projects switch
        {
            IReadOnlyList<ProjectInfo> list when list.Count > 0 => await AuthorizeAsync(list[0].Id, cancellationToken),
            IReadOnlyList<ProjectInfo> => Render(
                string.Empty,
                string.Empty,
                ExplorerTemplates.Notice("No projects yet", "Create a project to start exploring documents.")),
            SystemStorageError storage => Render(
                string.Empty,
                string.Empty,
                ExplorerTemplates.ErrorAlert("Could not load projects", storage.Message)),
            null => Render(
                string.Empty,
                string.Empty,
                ExplorerTemplates.ErrorAlert("Could not load projects", "The project list was unavailable.")),
        };
    }

    private async ValueTask<IResult> AuthorizeAsync(string projectId, CancellationToken cancellationToken)
    {
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AuthorizedProjectAccess granted => await LoadDatabasesAsync(granted.Project.Id, cancellationToken),
            AccessDenied denied when denied.StatusCode == StatusCodes.Status401Unauthorized => ExplorerHelper.LoginRedirect(),
            AccessDenied denied => Render(projectId, string.Empty, ExplorerTemplates.ErrorAlert("Access denied", denied.Error.Message)),
            null => ExplorerHelper.LoginRedirect(),
        };
    }

    private async ValueTask<IResult> LoadDatabasesAsync(string projectId, CancellationToken cancellationToken)
    {
        var outcome = await systemStore.ListDatabasesAsync(projectId, cancellationToken);
        return outcome switch
        {
            IReadOnlyList<DatabaseInfo> databases when databases.Count > 0 =>
                await LoadCollectionsAsync(projectId, databases, SelectDatabase(databases), cancellationToken),
            IReadOnlyList<DatabaseInfo> => Render(
                projectId,
                string.Empty,
                ExplorerTemplates.Notice("No databases yet", "Create a database in the Databases tab, then explore its documents here.")),
            SystemStorageError storage => Render(
                projectId,
                string.Empty,
                ExplorerTemplates.ErrorAlert("Could not load databases", storage.Message)),
            null => Render(
                projectId,
                string.Empty,
                ExplorerTemplates.ErrorAlert("Could not load databases", "The database list was unavailable.")),
        };
    }

    private async ValueTask<IResult> LoadCollectionsAsync(
        string projectId,
        IReadOnlyList<DatabaseInfo> databases,
        DatabaseInfo database,
        CancellationToken cancellationToken)
    {
        var engineKey = SystemStore.ProjectDbKey(projectId, database.Name);
        var outcome = await engine.ListCollectionsAsync(engineKey, cancellationToken);
        return outcome switch
        {
            IReadOnlyList<CollectionDefinition> collections when collections.Count > 0 => await LoadDocumentsAsync(
                new ExplorerScope(projectId, database.Name, engineKey, SelectCollection(collections).Name),
                databases,
                collections,
                cancellationToken),
            IReadOnlyList<CollectionDefinition> => Render(
                projectId,
                database.Name,
                ExplorerTemplates.Toolbar(projectId, databases, database.Name, [], null)
                    + ExplorerTemplates.Notice("No collections yet", "Create a collection in this database to start storing documents.")),
            StorageFailure storage => Render(
                projectId,
                database.Name,
                ExplorerTemplates.Toolbar(projectId, databases, database.Name, [], null)
                    + ExplorerTemplates.ErrorAlert("Could not load collections", storage.Detail)),
            null => Render(
                projectId,
                database.Name,
                ExplorerTemplates.Toolbar(projectId, databases, database.Name, [], null)
                    + ExplorerTemplates.ErrorAlert("Could not load collections", "The collection list was unavailable.")),
        };
    }

    private async ValueTask<IResult> LoadDocumentsAsync(
        ExplorerScope scope,
        IReadOnlyList<DatabaseInfo> databases,
        IReadOnlyList<CollectionDefinition> collections,
        CancellationToken cancellationToken)
    {
        var collection = SelectCollection(collections);
        var results = await ExplorerHelper.RunAsync(
            engine,
            scope,
            new QueryRequest(Limit: ExplorerHelper.DefaultLimit, Offset: 0),
            cancellationToken);
        var page = new ExplorerPage(scope, databases, collections, collection, results);
        var docTemplate = ExplorerHelper.DocTemplate(collection);
        var signals = ExplorerHelper.InitialSignals(scope.ProjectId, scope.Database, scope.Collection, docTemplate);
        return Stream(signals, ExplorerTemplates.Page(page));
    }

    private DatabaseInfo SelectDatabase(IReadOnlyList<DatabaseInfo> databases)
    {
        var requested = WebSession.QueryValue(HttpContext, "database");
        foreach (var database in databases)
        {
            if (database.Name == requested)
            {
                return database;
            }
        }

        return databases[0];
    }

    private CollectionDefinition SelectCollection(IReadOnlyList<CollectionDefinition> collections)
    {
        var requested = WebSession.QueryValue(HttpContext, "collection");
        foreach (var collection in collections)
        {
            if (collection.Name == requested)
            {
                return collection;
            }
        }

        return collections[0];
    }

    private static IResult Render(string projectId, string database, string bodyHtml) =>
        Stream(
            ExplorerHelper.InitialSignals(projectId, database, string.Empty, ExplorerHelper.SchemalessTemplate),
            bodyHtml);

    private static IResult Stream(string signalsJson, string bodyHtml)
    {
        var html = ExplorerTemplates.Workspace(bodyHtml);
        return DatastarSse.Stream(async (sse, cancellationToken) =>
        {
            await DatastarSse.PatchSignalsAsync(sse, signalsJson, cancellationToken: cancellationToken);
            await DatastarSse.PatchElementsAsync(sse, html, cancellationToken: cancellationToken);
        });
    }
}
