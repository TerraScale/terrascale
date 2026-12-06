using System.Text.Json.Nodes;
using TerraScale.Dashboard.Pages.Projects;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Explorer;

public sealed class ExplorerTabEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceTabEndpoint(scopes)
{
    protected override string TabKey => ExplorerView.Key;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        ExplorerView.RenderAsync(writer, scope, ExplorerState.From(view), timeProvider.GetUtcNow(), null, null, cancellationToken);
}

public sealed class ExplorerStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, TimeProvider timeProvider)
    : WorkspaceStreamEndpoint(scopes, live)
{
    protected override string TabKey => ExplorerView.Key;

    protected override bool Accepts(DashboardLiveEvent live, WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(live);
        if (live.Kind is DashboardLiveKinds.DatabaseDeleted or DashboardLiveKinds.ProjectDeleted
            || (live.Kind is DashboardLiveKinds.SystemChange && live.Collection is "databases"))
        {
            return true;
        }

        var state = ExplorerState.From(view);
        return !state.IsFirstPage && ExplorerView.Touches(live, state);
    }

    protected override ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken) =>
        ExplorerView.RenderAsync(writer, scope, ExplorerState.From(view), timeProvider.GetUtcNow(), trigger, null, cancellationToken);
}

public sealed class ExplorerQueryEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => ExplorerView.Key;

    protected override string ActionPath => "query";

    protected override ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return ValueTask.FromResult(NeedProject());
        }

        var state = ExplorerState.From(view) with { Offset = 0 };
        return ValueTask.FromResult(DatastarResults.Stream(async (writer, ct) =>
        {
            var model = await ExplorerView.LoadAsync(scope, state, timeProvider.GetUtcNow(), null, null, ct);
            await ExplorerView.PatchAsync(writer, model, ct);
            await DashboardResponses.RepointStreamAsync(writer, model.State.StreamUrl(projectId), ct);
            await DashboardResponses.ReplaceUrlAsync(writer, model.State.PageUrl(projectId), ct);
            await DashboardResponses.TabLoadedAsync(writer, ct);
        }));
    }
}

public abstract class ExplorerDocumentEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => ExplorerView.Key;

    protected override ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return ValueTask.FromResult(NeedProject());
        }

        var state = ExplorerState.From(view);
        if (state.Database.Length == 0 || state.Collection.Length == 0)
        {
            return ValueTask.FromResult(WorkspaceResponses.Invalid("Choose a database and collection first."));
        }

        var collection = scope.Client.Database(projectId, state.Database).Collection(state.Collection);
        return ChangeAsync(collection, form, ExplorerView.For(scope, state, timeProvider), cancellationToken);
    }

    protected abstract ValueTask<DatastarResponse> ChangeAsync(
        CollectionClient collection,
        DashboardForm form,
        WorkspaceRender render,
        CancellationToken cancellationToken);
}

public sealed class ExplorerInsertEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : ExplorerDocumentEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "insert";

    protected override async ValueTask<DatastarResponse> ChangeAsync(
        CollectionClient collection,
        DashboardForm form,
        WorkspaceRender render,
        CancellationToken cancellationToken)
    {
        var input = ExplorerSamples.Parse(form.Raw("json"));
        return input switch
        {
            JsonObject document => Inserted(await collection.InsertAsync(document, cancellationToken), collection.Name, render),
            DocumentInputInvalid invalid => WorkspaceResponses.Invalid(invalid.Message),
        };
    }

    private static DatastarResponse Inserted(InsertDocumentOutcome outcome, string collection, WorkspaceRender render) => outcome switch
    {
        StoredDocument document => WorkspaceResponses.Success("Document inserted", $"{collection}/{document.Id} created at {DashboardFormat.Time(document.CreatedAt)}.", render, ExplorerView.InsertFormId),
        ApiFailure failure => WorkspaceResponses.Failure(failure, render),
    };
}

public sealed class ExplorerUpdateEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : ExplorerDocumentEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "update";

    protected override async ValueTask<DatastarResponse> ChangeAsync(
        CollectionClient collection,
        DashboardForm form,
        WorkspaceRender render,
        CancellationToken cancellationToken)
    {
        var id = form["id"];
        if (id.Length == 0)
        {
            return WorkspaceResponses.Invalid("Choose a document to update.");
        }

        return ExplorerVersion.Parse(form[ExplorerVersion.FieldName]) switch
        {
            DateTimeOffset version => await SaveAsync(collection, id, form, version, render, cancellationToken),
            ExplorerVersionAbsent => await SaveAsync(collection, id, form, null, render, cancellationToken),
            ExplorerVersionInvalid invalid => WorkspaceResponses.Invalid(invalid.Message),
        };
    }

    private static async ValueTask<DatastarResponse> SaveAsync(
        CollectionClient collection,
        string id,
        DashboardForm form,
        DateTimeOffset? expected,
        WorkspaceRender render,
        CancellationToken cancellationToken)
    {
        var input = ExplorerSamples.Parse(form.Raw("json"));
        var replace = string.Equals(form["mode"], ExplorerView.ReplaceMode, StringComparison.Ordinal);
        return input switch
        {
            JsonObject document when replace => Replaced(await ReplaceAsync(collection, id, document, expected, cancellationToken), collection, id, render),
            JsonObject changes => Updated(
                await collection.UpdateAsync(id, changes, new UpdateOptions { ExpectedUpdatedAt = expected }, cancellationToken),
                collection,
                id,
                render),
            DocumentInputInvalid invalid => WorkspaceResponses.Invalid(invalid.Message),
        };
    }

    private static Task<UpsertDocumentOutcome> ReplaceAsync(
        CollectionClient collection,
        string id,
        JsonObject document,
        DateTimeOffset? expected,
        CancellationToken cancellationToken) =>
        expected is { } version
            ? collection.UpsertAsync(id, document, version, cancellationToken)
            : collection.UpsertAsync(id, document, cancellationToken);

    private static DatastarResponse Replaced(UpsertDocumentOutcome outcome, CollectionClient collection, string id, WorkspaceRender render) => outcome switch
    {
        StoredDocument document => Saved("Document replaced", $"{collection.Name}/{document.Id} replaced with PUT at {DashboardFormat.Time(document.UpdatedAt)}.", collection.Name, document, render),
        ApiFailure failure => Failed(failure, collection, id, render),
    };

    private static DatastarResponse Updated(UpdateDocumentOutcome outcome, CollectionClient collection, string id, WorkspaceRender render) => outcome switch
    {
        StoredDocument document => Saved("Document updated", $"{collection.Name}/{document.Id} updated at {DashboardFormat.Time(document.UpdatedAt)}.", collection.Name, document, render),
        ApiFailure failure => Failed(failure, collection, id, render),
    };

    private static DatastarResponse Saved(string title, string message, string collection, StoredDocument document, WorkspaceRender render) =>
        DatastarResults.Stream(async (writer, cancellationToken) =>
        {
            await render(writer, null, cancellationToken);
            await ExplorerVersion.PatchAsync(writer, collection, document, cancellationToken);
            await DashboardResponses.PatchToastAsync(writer, DashboardTones.Ok, message, title, cancellationToken);
        });

    private static DatastarResponse Failed(ApiFailure failure, CollectionClient collection, string id, WorkspaceRender render)
    {
        if (!ExplorerVersion.IsConflict(failure))
        {
            return WorkspaceResponses.Failure(failure, render);
        }

        var error = ExplorerVersion.ConflictError(failure, collection.Name, id);
        return DatastarResults.Stream(async (writer, cancellationToken) =>
        {
            var latest = await collection.GetAsync(id, cancellationToken);
            await render(writer, error, cancellationToken);
            await (latest switch
            {
                StoredDocument document => ExplorerVersion.PatchAsync(writer, collection.Name, document, cancellationToken),
                ApiFailure => ValueTask.CompletedTask,
            });
            await DashboardResponses.PatchToastAsync(writer, error.Tone, error.Message, error.Title, cancellationToken);
        });
    }
}

public sealed class ExplorerDeleteEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : ExplorerDocumentEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "delete";

    protected override async ValueTask<DatastarResponse> ChangeAsync(
        CollectionClient collection,
        DashboardForm form,
        WorkspaceRender render,
        CancellationToken cancellationToken)
    {
        var id = form["id"];
        if (id.Length == 0)
        {
            return WorkspaceResponses.Invalid("Choose a document to delete.");
        }

        var deleted = await collection.DeleteAsync(id, cancellationToken);
        return deleted switch
        {
            DeletedResponse => WorkspaceResponses.Success("Document deleted", $"{collection.Name}/{id} was removed.", render),
            ApiFailure failure => WorkspaceResponses.Failure(failure, render),
        };
    }
}
