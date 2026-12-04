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
        if (live.Kind is DashboardLiveKinds.SystemChange or DashboardLiveKinds.DatabaseDeleted or DashboardLiveKinds.ProjectDeleted)
        {
            return true;
        }

        if (live.Kind is not (DashboardLiveKinds.DocumentInsert or DashboardLiveKinds.DocumentUpdate or DashboardLiveKinds.DocumentDelete))
        {
            return false;
        }

        var state = ExplorerState.From(view);
        return (state.Database.Length == 0 || string.Equals(live.Database, state.Database, StringComparison.Ordinal))
            && (state.Collection.Length == 0 || string.Equals(live.Collection, state.Collection, StringComparison.Ordinal));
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

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return NeedProject();
        }

        var state = ExplorerState.From(view) with { Offset = 0 };
        var model = await ExplorerView.LoadAsync(scope, state, timeProvider.GetUtcNow(), null, null, cancellationToken);
        var pageUrl = model.State.PageUrl(projectId);
        if (model.Error is { } error)
        {
            return WorkspaceResponses.Failure(error, (writer, banner, ct) => PatchAsync(writer, model with { Error = banner }, ct));
        }

        return DatastarResults.Stream(async (writer, ct) =>
        {
            await PatchAsync(writer, model, ct);
            await DashboardResponses.PatchToastAsync(writer, DashboardTones.Ok, Summary(model), "Query complete", ct);
            await writer.RedirectAsync(pageUrl, ct);
        });
    }

    private static ValueTask PatchAsync(DatastarWriter writer, ExplorerModel model, CancellationToken cancellationToken) =>
        DashboardResponses.PatchTabAsync<ExplorerTab>(writer, DashboardResponses.Parameters((nameof(ExplorerTab.Model), model)), cancellationToken);

    private static string Summary(ExplorerModel model) =>
        model.Page is { } page
            ? $"{page.Items.Count} of {DashboardFormat.Count(page.Total)} documents from {model.State.Collection}{(model.State.Include.Count > 0 ? $" including {model.State.IncludeText}" : string.Empty)}."
            : "No collection selected.";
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
        StoredDocument document => WorkspaceResponses.Success("Document inserted", $"{collection}/{document.Id} created at {DashboardFormat.Time(document.CreatedAt)}.", render),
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

        var input = ExplorerSamples.Parse(form.Raw("json"));
        return input switch
        {
            JsonObject changes => Updated(await collection.UpdateAsync(id, changes, cancellationToken), collection.Name, render),
            DocumentInputInvalid invalid => WorkspaceResponses.Invalid(invalid.Message),
        };
    }

    private static DatastarResponse Updated(UpdateDocumentOutcome outcome, string collection, WorkspaceRender render) => outcome switch
    {
        StoredDocument document => WorkspaceResponses.Success("Document updated", $"{collection}/{document.Id} updated at {DashboardFormat.Time(document.UpdatedAt)}.", render),
        ApiFailure failure => WorkspaceResponses.Failure(failure, render),
    };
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
