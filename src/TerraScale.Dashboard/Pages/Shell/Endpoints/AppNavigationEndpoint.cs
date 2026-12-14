using TerraScale.Dashboard.Components;
using TerraScale.Dashboard.Pages.Shell.Models;
using TerraScale.Dashboard.Pages.Shell.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Shell.Endpoints;

public sealed class AppNavigationEndpoint(DashboardSession session, DashboardSdkFactory sdk, ShellViewModel viewModel) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get(DashboardTabs.NavigateRoute);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var target = ShellViewModel.Parse(DashboardUrls.Query(HttpContext, DashboardTabs.NavigateQuery));
        if (target.Tab is not { } tab)
        {
            return DatastarResults.Redirect(DashboardUrls.AppHome);
        }

        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser user => await NavigateAsync(user, tab, target, cancellationToken),
            DashboardAnonymous anonymous => DashboardResponses.SignInRedirect(target.Path, anonymous.SessionEnded),
            DashboardUnavailable => DatastarResults.Redirect(target.Path),
        };
    }

    private async ValueTask<DatastarResponse> NavigateAsync(DashboardUser user, DashboardTab tab, ShellTarget target, CancellationToken cancellationToken)
    {
        var state = await ShellViewModel.LoadAsync(
            sdk.ForToken(HttpContext, user.Token),
            target.ProjectId,
            DashboardCookies.Read(HttpContext, DashboardCookies.Project),
            cancellationToken);
        if (target.ProjectId.Length > 0 && state.ActiveProject is null)
        {
            return DatastarResults.Redirect(target.Path);
        }

        ShellRequest.RememberProject(HttpContext, state.ActiveProject);
        var navigation = viewModel.BuildNavigation(tab, target, state);
        var main = DashboardResponses.Parameters(
            (nameof(WorkspaceMain.User), user),
            (nameof(WorkspaceMain.Options), sdk.Options),
            (nameof(WorkspaceMain.Tab), navigation.Tab),
            (nameof(WorkspaceMain.Projects), navigation.State.Projects),
            (nameof(WorkspaceMain.ActiveProjectId), navigation.State.ActiveProject?.Id),
            (nameof(WorkspaceMain.ProjectsError), navigation.State.ProjectsError),
            (nameof(WorkspaceMain.Summary), navigation.State.Summary),
            (nameof(WorkspaceMain.PlatformOwner), navigation.State.PlatformOwner),
            (nameof(WorkspaceMain.StreamUrl), navigation.StreamUrl));
        return DatastarResults.Stream(async (writer, ct) =>
        {
            await writer.PatchSignalsAsync(DashboardResponses.Signals(navigation.Signals), cancellationToken: ct);
            await writer.PatchComponentAsync<WorkspaceMain>(main, DashboardTabs.MainSelector, DatastarPatchMode.Outer, ct);
            await writer.PatchComponentAsync<ProjectPicker>(
                DashboardResponses.Parameters(
                    (nameof(ProjectPicker.Tab), navigation.Tab),
                    (nameof(ProjectPicker.Projects), navigation.State.Projects),
                    (nameof(ProjectPicker.ActiveProjectId), navigation.State.ActiveProject?.Id)),
                $"#{ProjectPicker.Id}",
                DatastarPatchMode.Outer,
                ct);
            await writer.ExecuteScriptAsync($"document.title = {navigation.PageTitle};", autoRemove: true, ct);
        });
    }
}
