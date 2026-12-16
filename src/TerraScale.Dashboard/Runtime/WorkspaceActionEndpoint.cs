using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Runtime;

public abstract class WorkspaceActionEndpoint(DashboardTabScopes scopes) : EndpointWithoutRequest<DatastarResponse>
{
    protected abstract string TabKey { get; }

    protected bool IsPlatformProject(string projectId) => scopes.IsPlatformProject(projectId);

    protected abstract string ActionPath { get; }

    public override void Configure()
    {
        Post($"/app/_/{TabKey}/{ActionPath}");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var view = WorkspaceView.From(HttpContext, TabKey, form);
        return await scopes.RespondAsync(HttpContext, TabKey, scope => ExecuteAsync(scope, form, view, cancellationToken), cancellationToken);
    }

    protected abstract ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken);

    protected static DatastarResponse NeedProject() =>
        WorkspaceResponses.Invalid("Select or create a project first.");
}

public abstract class WorkspaceTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live) : EndpointWithoutRequest<DatastarResponse>, IWorkspaceFrame
{
    ValueTask IWorkspaceFrame.RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        RenderAsync(writer, scope, view, cancellationToken);

    protected abstract string TabKey { get; }

    public override void Configure()
    {
        Get($"/app/_/tabs/{TabKey}");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var view = WorkspaceView.FromRequest(HttpContext, TabKey);
        var query = HttpContext.Request.Query;
        if (DashboardTabs.Find(TabKey) is { Live: false })
        {
            return scopes.RespondFeedAsync(
                HttpContext,
                TabKey,
                scope => ValueTask.FromResult(DatastarResults.Stream(async (writer, ct) =>
                {
                    await RenderAsync(writer, scope, view, ct);
                    await DashboardResponses.TabLoadedAsync(writer, ct);
                })),
                cancellationToken);
        }

        return scopes.RespondAsync(
            HttpContext,
            TabKey,
            scope => ValueTask.FromResult(DatastarResults.Stream(async (writer, ct) =>
            {
                var rendered = live.PrimeRenderMark(scope, includeProjectDocuments: FollowsDocuments(view));
                await RenderAsync(writer, scope, view, ct);
                var streamUrl = DashboardTabs.StreamUrl(TabKey, scope.ProjectId, query);
                await DashboardResponses.RepointStreamAsync(writer, rendered is not null ? DashboardLiveFeed.WithRenderMark(streamUrl, rendered) : streamUrl, ct);
                await DashboardResponses.TabLoadedAsync(writer, ct);
            })),
            cancellationToken);
    }

    protected virtual bool FollowsDocuments(WorkspaceView view) => false;

    protected abstract ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken);
}

public abstract class WorkspaceStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live) : EndpointWithoutRequest<DatastarResponse>, IWorkspaceFrame
{
    ValueTask IWorkspaceFrame.RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        RenderAsync(writer, scope, view, null, cancellationToken);

    protected abstract string TabKey { get; }

    public override void Configure()
    {
        Get($"/app/_/stream/{TabKey}");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var view = WorkspaceView.FromRequest(HttpContext, TabKey);
        return scopes.RespondStreamAsync(
            HttpContext,
            TabKey,
            scope => ValueTask.FromResult(live.Stream(
                scope,
                (writer, trigger, ct) => RenderAsync(writer, scope, view, trigger, ct),
                change => Accepts(change, view),
                DashboardUrls.Query(HttpContext, DashboardLiveFeed.RenderedQuery),
                includeProjectDocuments: FollowsDocuments(view))),
            cancellationToken);
    }

    protected virtual bool FollowsDocuments(WorkspaceView view) => false;

    protected abstract bool Accepts(DashboardLiveEvent live, WorkspaceView view);

    protected abstract ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken);
}
