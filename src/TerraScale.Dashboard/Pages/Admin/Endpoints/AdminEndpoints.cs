using TerraScale.Dashboard.Pages.Admin.Models;
using TerraScale.Dashboard.Pages.Admin.ViewModels;
using TerraScale.Dashboard.Pages.Admin.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Admin.Endpoints;

internal static class AdminRenderer
{
    private static readonly string Selector =
        $"{DashboardTabs.MainSelector}[data-tab='{AdminTabModel.Tab}'] {DashboardTabs.TargetSelector}";

    internal static ValueTask<AdminTabModel> LoadAsync(DashboardTabScope scope, DashboardOptions options, WorkspaceView view, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(view);
        return AdminTabViewModel.LoadAsync(scope, options.PlatformProjectId, view, cancellationToken);
    }

    internal static async ValueTask<AdminTabModel> RenderAdminAsync(DatastarWriter writer, DashboardTabScope scope, DashboardOptions options, WorkspaceView view, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var model = await LoadAsync(scope, options, view, cancellationToken);
        await writer.PatchComponentAsync<AdminTab>(
            DashboardResponses.Parameters((nameof(AdminTab.Model), model)),
            Selector,
            DatastarPatchMode.Inner,
            cancellationToken);
        return model;
    }

    internal static ValueTask ReplaceUrlAsync(DatastarWriter writer, string url, CancellationToken cancellationToken) =>
        writer.ExecuteScriptAsync(
            $"if (document.querySelector({DashboardJson.JsString(Selector)})) history.replaceState(null, '', {DashboardJson.JsString(url)});",
            autoRemove: true,
            cancellationToken);
}

public sealed class AdminTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, DashboardOptions options) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => AdminTabModel.Tab;

    protected override async ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        _ = await AdminRenderer.RenderAdminAsync(writer, scope with { ProjectId = options.PlatformProjectId }, options, view, cancellationToken);
}

public sealed class FindOwnerEndpoint(DashboardTabScopes scopes, DashboardOptions options) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => AdminTabModel.Tab;

    protected override string ActionPath => AdminTabModel.FindOwnerAction;

    protected override ValueTask<DatastarResponse> ExecuteAsync(DashboardTabScope scope, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return ValueTask.FromResult(DatastarResults.Stream(async (writer, ct) =>
        {
            var model = await AdminRenderer.RenderAdminAsync(writer, scope with { ProjectId = options.PlatformProjectId }, options, view, ct);
            await AdminRenderer.ReplaceUrlAsync(writer, AdminTabModel.Page(model.SelectedKey, model.LookupOwner), ct);
            await DashboardResponses.TabLoadedAsync(writer, ct);
        }));
    }
}

public abstract class AdminCommandEndpoint(DashboardTabScopes scopes, DashboardOptions options) : ConsoleCommandEndpoint(scopes)
{
    protected override string TabKey => AdminTabModel.Tab;

    protected override ValueTask<DatastarResponse> ExecuteAsync(DashboardTabScope scope, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return base.ExecuteAsync(scope with { ProjectId = options.PlatformProjectId }, form, view, cancellationToken);
    }

    protected override async ValueTask RenderTabAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        _ = await AdminRenderer.RenderAdminAsync(writer, scope, options, view, cancellationToken);
}

public sealed class ChangePlatformGateEndpoint(DashboardTabScopes scopes, DashboardOptions options) : AdminCommandEndpoint(scopes, options)
{
    protected override string ActionPath => AdminTabModel.Action;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AdminTabViewModel.ChangeAsync(scope, projectId, form, cancellationToken);
}

public sealed class ChangeProjectPlanEndpoint(DashboardTabScopes scopes, DashboardOptions options) : AdminCommandEndpoint(scopes, options)
{
    protected override string ActionPath => AdminTabModel.ProjectPlanAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AdminTabViewModel.ChangeProjectPlanAsync(scope, projectId, form, cancellationToken);
}
