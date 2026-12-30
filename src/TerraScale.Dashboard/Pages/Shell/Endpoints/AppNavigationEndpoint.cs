using Microsoft.Extensions.Logging;
using TerraScale.Dashboard.Components;
using TerraScale.Dashboard.Pages.Billing.Models;
using TerraScale.Dashboard.Pages.Explorer.Models;
using TerraScale.Dashboard.Pages.Health.Models;
using TerraScale.Dashboard.Pages.Setup.Models;
using TerraScale.Dashboard.Pages.Shell.Models;
using TerraScale.Dashboard.Pages.Shell.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Shell.Endpoints;

public sealed partial class AppNavigationEndpoint(
    DashboardSession session,
    DashboardSdkFactory sdk,
    ShellViewModel viewModel,
    DashboardTabScopes scopes,
    DashboardLiveFeed live,
    TimeProvider clock,
    ILogger<AppNavigationEndpoint> logger) : EndpointWithoutRequest<DatastarResponse>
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
        FirstPaint.Begin(HttpContext);
        var target = ShellViewModel.Parse(DashboardUrls.Query(HttpContext, DashboardTabs.NavigateQuery));
        if (target.RedirectUrl is { Length: > 0 } redirect)
        {
            return DatastarResults.Redirect(redirect);
        }

        if (target.Tab is not { } tab)
        {
            var queryStart = target.Path.IndexOf('?', StringComparison.Ordinal);
            return DatastarResults.Redirect(DashboardUrls.AppHome + (queryStart >= 0 ? target.Path[queryStart..] : string.Empty));
        }

        var start = clock.GetTimestamp();
        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser user => await NavigateAsync(user, tab, target, start, cancellationToken),
            DashboardAnonymous anonymous => DashboardResponses.SignInRedirect(target.Path, anonymous.SessionEnded),
            DashboardUnavailable => DatastarResults.Redirect(target.Path),
        };
    }

    private async ValueTask<DatastarResponse> NavigateAsync(DashboardUser user, DashboardTab tab, ShellTarget target, long start, CancellationToken cancellationToken)
    {
        var client = sdk.ForToken(HttpContext, user.Token);
        var state = await ShellViewModel.LoadAsync(
            client,
            target.ProjectId,
            DashboardCookies.Read(HttpContext, DashboardCookies.Project),
            cancellationToken);
        if ((tab.Key is DashboardTabs.AdminKey or DashboardTabs.ConsoleSignInKey) && state.ProjectsError is not null)
        {
            return DatastarResults.Redirect(target.Path);
        }

        if (!user.Products.Allows(tab.Key) || (tab.Key is DashboardTabs.AdminKey or DashboardTabs.ConsoleSignInKey) && !state.PlatformOwner)
        {
            return DatastarResults.Redirect(DashboardTabs.PageUrl(DashboardTabs.DefaultKey, null));
        }

        if (target.ProjectId.Length > 0 && state.ActiveProject is null)
        {
            return DatastarResults.Redirect(target.Path);
        }

        if (SetupRoutes.StartsFirstRun(tab, target.ProjectId, state))
        {
            return DatastarResults.Redirect(SetupRoutes.PageUrl());
        }

        state = await ShellViewModel.WithFirstStepsAsync(HttpContext, client, user, state, clock.GetUtcNow(), cancellationToken);
        ShellRequest.RememberProject(HttpContext, state.ActiveProject);
        var navigation = viewModel.BuildNavigation(tab, target, state);
        var active = state.ActiveProject;
        var frame = navigation.StreamUrl is null || scopes.IsPlatformProject(active?.Id)
            || tab.Key == BillingRoutes.Key && target.Query.ContainsKey(BillingRoutes.CheckoutQuery)
            ? null
            : HttpContext.RequestServices.GetKeyedService<IWorkspaceFrame>(tab.Key);
        var version = state.VersionFor(user);
        var bodyOnly = string.Equals(version, DashboardUrls.Query(HttpContext, DashboardTabs.ShellQuery), StringComparison.Ordinal);
        var main = DashboardResponses.Parameters(
            (nameof(WorkspaceMain.BodyOnly), bodyOnly),
            (nameof(WorkspaceMain.ShellVersion), version),
            (nameof(WorkspaceMain.User), user),
            (nameof(WorkspaceMain.Options), sdk.Options),
            (nameof(WorkspaceMain.Tab), navigation.Tab),
            (nameof(WorkspaceMain.Projects), navigation.State.Projects),
            (nameof(WorkspaceMain.ActiveProjectId), navigation.State.ActiveProject?.Id),
            (nameof(WorkspaceMain.ProjectsError), navigation.State.ProjectsError),
            (nameof(WorkspaceMain.Summary), navigation.State.Summary),
            (nameof(WorkspaceMain.PlatformOwner), navigation.State.PlatformOwner),
            (nameof(WorkspaceMain.Early), navigation.State.Early),
            (nameof(WorkspaceMain.EndedKeys), navigation.State.EndedKeys),
            (nameof(WorkspaceMain.StreamUrl), frame is null ? navigation.StreamUrl : null),
            (nameof(WorkspaceMain.Pending), true));
        return DatastarResults.Stream(async (writer, ct) =>
        {
            await writer.ExecuteScriptAsync(bodyOnly ? WorkspaceMain.StageBody(tab) : WorkspaceMain.StageScript, autoRemove: true, ct);
            await writer.PatchSignalsAsync(DashboardResponses.Signals(navigation.Signals), cancellationToken: ct);
            await writer.PatchComponentAsync<WorkspaceMain>(main, bodyOnly ? WorkspaceMain.LeavingBodySelector : DashboardTabs.LeavingMainSelector, DatastarPatchMode.After, ct);
            await writer.ExecuteScriptAsync($"document.title = {navigation.PageTitle};", autoRemove: true, ct);
            if (frame is not null)
            {
                var scope = new DashboardTabScope(user, client, tab, active?.Id) { InitialProject = active, InitialShell = state };
                var view = WorkspaceView.FromQuery(target.Query);
                var mark = tab.Live
                    ? tab.Key == HealthRoutes.Key
                        ? live.RenderMark()
                        : live.PrimeRenderMark(scope, includeProjectDocuments: tab.Key == ExplorerRoutes.Key && ExplorerRoutes.FollowsDocuments(ExplorerState.From(view)))
                    : null;
                await frame.RenderAsync(writer, scope, view, ct);
                await DashboardResponses.TabLoadedAsync(writer, ct);
                if (tab.Live)
                {
                    var streamUrl = mark is not null && !FirstPaint.NeedsRefresh(HttpContext) ? DashboardLiveFeed.WithRenderMark(navigation.StreamUrl!, mark) : navigation.StreamUrl!;
                    await DashboardResponses.RepointStreamAsync(writer, streamUrl, ct);
                }
            }

            var elapsed = clock.GetElapsedTime(start);
            if (elapsed >= TimeSpan.FromSeconds(1))
            {
                LogSlowNavigation(logger, tab.Key, (long)elapsed.TotalMilliseconds);
            }
        });
    }

    [LoggerMessage(EventId = 7312, Level = LogLevel.Warning, Message = "Console navigation to {Tab} took {ElapsedMs} ms")]
    private static partial void LogSlowNavigation(ILogger logger, string tab, long elapsedMs);
}
