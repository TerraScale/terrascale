using TerraScale.Dashboard.Components;
using TerraScale.Dashboard.Pages.Overview.Models;
using TerraScale.Dashboard.Pages.Overview.ViewModels;
using TerraScale.Dashboard.Pages.Overview.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Overview.Endpoints;

public sealed class OverviewTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, DashboardOptions options, TimeProvider clock) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => OverviewRoutes.Key;

    protected override async ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            await PatchNoProjectAsync(writer, cancellationToken);
            return;
        }

        var range = OverviewRoutes.RangeOf(view);
        if (scope.InitialProject is { } active && string.Equals(active.Id, projectId, StringComparison.Ordinal))
        {
            await PatchOverviewAsync(writer, scope.Client, active, range, cancellationToken);
            return;
        }

        var requested = view[DashboardTabScopes.ProjectQuery].Length > 0;
        await (await scope.Client.Projects.GetProjectAsync(projectId, cancellationToken) switch
        {
            ProjectInfo project => PatchOverviewAsync(writer, scope.Client, project, range, cancellationToken),
            ApiFailure failure when !requested && failure is NotFound or Forbidden => PatchNoProjectAsync(writer, cancellationToken),
            ApiFailure failure => DashboardResponses.TabFailedAsync(
                writer, DashboardErrorMapper.Map(failure), DashboardTabs.PageUrl(TabKey, projectId), false, cancellationToken),
        });
    }

    private async ValueTask PatchOverviewAsync(
        DatastarWriter writer,
        TerraScaleClient client,
        ProjectInfo project,
        string range,
        CancellationToken cancellationToken)
    {
        var model = await OverviewViewModel.LoadAsync(client, project, range, options.HostingEnabled, clock, cancellationToken);
        await DashboardResponses.PatchTabAsync<OverviewTab>(writer, DashboardResponses.Parameters((nameof(OverviewTab.Model), model)), cancellationToken);
    }

    private static ValueTask PatchNoProjectAsync(DatastarWriter writer, CancellationToken cancellationToken) =>
        DashboardResponses.PatchTabAsync<FirstProjectCard>(writer, DashboardResponses.Parameters(), cancellationToken);
}

public sealed class OverviewTrafficEndpoint(DashboardTabScopes scopes, TimeProvider clock) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get(OverviewRoutes.TrafficRoute);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var range = OverviewRoutes.RangeOf(DashboardUrls.Query(HttpContext, OverviewRoutes.RangeQuery));
        return scopes.RespondAsync(
            HttpContext,
            OverviewRoutes.Key,
            scope => ValueTask.FromResult(DatastarResults.Stream(async (writer, ct) =>
            {
                if (scope.ProjectId is { Length: > 0 } projectId)
                {
                    var traffic = await OverviewViewModel.LoadTrafficAsync(scope.Client, projectId, range, clock, ct);
                    await writer.PatchComponentAsync<OverviewTrafficPanel>(
                        DashboardResponses.Parameters((nameof(OverviewTrafficPanel.Traffic), traffic)),
                        OverviewRoutes.TrafficSelector(projectId),
                        DatastarPatchMode.Outer,
                        ct);
                }

                await DashboardResponses.TabLoadedAsync(writer, ct);
            })),
            cancellationToken);
    }
}

public sealed class OverviewConnectEndpoint(DashboardTabScopes scopes) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get(OverviewRoutes.ConnectRoute);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        return scopes.RespondAsync(
            HttpContext,
            OverviewRoutes.Key,
            scope => ValueTask.FromResult(DatastarResults.Stream(async (writer, ct) =>
            {
                if (scope.ProjectId is not { Length: > 0 } projectId)
                {
                    return;
                }

                var selector = OverviewRoutes.ConnectSelector(projectId);
                if (scope.InitialProject is { } active && string.Equals(active.Id, projectId, StringComparison.Ordinal))
                {
                    await PatchConnectAsync(writer, active, selector, ct);
                    return;
                }

                await (await scope.Client.Projects.GetProjectAsync(projectId, ct) switch
                {
                    ProjectInfo project => PatchConnectAsync(writer, project, selector, ct),
                    ApiFailure failure => writer.PatchComponentAsync<ErrorBanner>(
                        DashboardResponses.Parameters(
                            (nameof(ErrorBanner.Error), DashboardErrorMapper.Map(failure) with { Title = "Connection details unavailable" }),
                            (nameof(ErrorBanner.RetryUrl), OverviewRoutes.PageUrl(OverviewRoutes.Key, projectId, DashboardTabs.ConnectAnchor)),
                            (nameof(ErrorBanner.Id), "overview-connect-api-error")),
                        selector,
                        DatastarPatchMode.Inner,
                        ct),
                });
            })),
            cancellationToken);
    }

    private static ValueTask PatchConnectAsync(
        DatastarWriter writer,
        ProjectInfo project,
        string selector,
        CancellationToken cancellationToken) =>
        project.IsPlatform
            ? writer.PatchElementsAsync(
                "<p class=\"muted\">Only the platform owner can access this project. API keys and team invitations are disabled.</p>",
                selector,
                DatastarPatchMode.Replace,
                cancellationToken)
            : writer.PatchComponentAsync<OverviewConnectPanel>(
                DashboardResponses.Parameters((nameof(OverviewConnectPanel.Project), project)),
                selector,
                DatastarPatchMode.Replace,
                cancellationToken);
}
