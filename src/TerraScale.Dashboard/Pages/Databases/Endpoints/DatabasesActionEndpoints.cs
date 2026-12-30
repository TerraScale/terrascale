using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Pages.Databases.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Databases.Endpoints;

public abstract class DatabaseActionEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => DatabasesRoutes.Key;

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(form);
        ArgumentNullException.ThrowIfNull(view);
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return NeedProject();
        }

        var collection = ActionPath is not "collections/create" && view[DatabasesRoutes.CollectionField] is { Length: > 0 } selected ? selected : form["collection"];
        return await RunAsync(scope, projectId, form, view, cancellationToken) switch
        {
            DatabaseRedirected redirected => DatastarResults.Redirect(redirected.Url),
            DatabaseMutated mutated => FinishMutated(mutated, scope, projectId, view, collection),
            DatabaseValidationFailed invalid => WorkspaceResponses.Invalid(invalid.Message),
            DatabaseApiFailed failed => ToastOnly
                ? DashboardErrorMapper.Toast(failed.Failure)
                : WorkspaceResponses.Failure(
                    failed.Failure,
                    DatabasesRenderer.For(viewModel, scope, view, failed.SelectedDatabase, collection)),
        };
    }

    private DatastarResponse FinishMutated(
        DatabaseMutated mutated,
        DashboardTabScope scope,
        string projectId,
        WorkspaceView view,
        string collection)
    {
        var response = WorkspaceResponses.Success(
            mutated.Title,
            mutated.Message,
            DatabasesRenderer.For(viewModel, scope, view, mutated.SelectedDatabase, collection),
            DatabasesRoutes.FormId(mutated.ResetFormId, projectId, mutated.SelectedDatabase, collection));
        var address = ActionPath is "delete" ? DatabasesQuery.From(view).WithDatabase(mutated.SelectedDatabase).ReplaceScript() : string.Empty;
        return ActionPath switch
        {
            "delete" => response
                .Then((writer, ct) => writer.ExecuteScriptAsync($"document.querySelectorAll('dialog[open]').forEach(d => d.close()); {address}", autoRemove: true, ct))
                .Then((writer, ct) => scope.RepointStreamAsync(writer, DirectoryStreamUrl(projectId, view), ct)),
            "backups/restore" => response.Then((writer, ct) => writer.ExecuteScriptAsync("document.querySelectorAll('dialog[open]').forEach(d => d.close());", autoRemove: true, ct)),
            "collections/drop" => response.Then((writer, ct) => writer.ExecuteScriptAsync(
                $"try {{ localStorage.removeItem({DashboardJson.JsString(SchemaEditorContext.DraftKey(scope.User.Id, projectId, mutated.SelectedDatabase, collection))}); }} catch {{}} document.querySelectorAll('dialog[open]').forEach(d => d.close());",
                autoRemove: true,
                ct)),
            "collections/create" => response.Then((writer, ct) => writer.ExecuteScriptAsync(
                $"history.replaceState(history.state, '', {DashboardJson.JsString(DatabasesRoutes.TabUrl(projectId, mutated.SelectedDatabase, "schema", collection, view[DatabasesRoutes.TenantField]))});",
                autoRemove: true,
                ct)),
            _ => response,
        };
    }

    private static string DirectoryStreamUrl(string projectId, WorkspaceView view)
    {
        var fields = DatabasesQuery.From(view).Directory().Encode();
        var url = DashboardTabs.StreamUrl(DatabasesRoutes.Key, projectId);
        return fields.Length == 0 ? url : $"{url}&{fields}";
    }

    protected virtual bool ToastOnly => ActionPath is "collections/create" or "channels/broadcast";

    protected abstract ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken);
}

public sealed class DatabasesCreateEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "create";

    protected override bool ToastOnly => true;

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        DatabasesViewModel.CreateAsync(
            scope.Client,
            projectId,
            new CreateDatabaseInput(
                form["name"],
                view[DatabasesRoutes.DatabaseField],
                form.All("regions"),
                form["consistency"]),
            cancellationToken);
}

public sealed class DatabasesDeleteEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "delete";

    protected override bool ToastOnly => true;

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        DatabasesViewModel.DeleteAsync(scope.Client, projectId, form[DatabasesRoutes.DatabaseField], form[DashboardConfirm.NameField], cancellationToken);
}

public sealed class DatabasesConsistencyEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "consistency";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        DatabasesViewModel.ChangeConsistencyAsync(scope.Client, projectId, form[DatabasesRoutes.DatabaseField], form["consistency"], cancellationToken);
}

public sealed class DatabasesEvictEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "evict";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        DatabasesViewModel.EvictAsync(scope.Client, projectId, form[DatabasesRoutes.DatabaseField], cancellationToken);
}

public sealed class DatabasesHydrateEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "hydrate";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        DatabasesViewModel.HydrateAsync(scope.Client, projectId, form[DatabasesRoutes.DatabaseField], cancellationToken);
}

public sealed class DatabaseBackupCreateEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "backups/create";

    protected override bool ToastOnly => true;

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        DatabasesViewModel.CreateBackupAsync(
            scope.Client,
            projectId,
            new CreateBackupInput(form[DatabasesRoutes.DatabaseField], form["label"]),
            cancellationToken);
}

public sealed class DatabaseBackupRestoreEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "backups/restore";

    protected override bool ToastOnly => true;

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        DatabasesViewModel.RestoreBackupAsync(
            scope.Client,
            projectId,
            new BackupTargetInput(form[DatabasesRoutes.DatabaseField], form["backupId"]),
            form[DashboardConfirm.NameField],
            cancellationToken);
}

public sealed class DatabaseBackupDeleteEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "backups/delete";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        DatabasesViewModel.DeleteBackupAsync(
            scope.Client,
            projectId,
            new BackupTargetInput(form[DatabasesRoutes.DatabaseField], form["backupId"]),
            cancellationToken);
}
