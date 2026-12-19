using System.Runtime.CompilerServices;
using TerraScale.Dashboard.Pages.Health.Models;
using TerraScale.Dashboard.Pages.Health.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Health.Endpoints;

internal static class HealthRenderer
{
    private sealed class ProbeCache
    {
        public readonly Lock Gate = new();
        public HealthSnapshot? Snapshot;
        public DateTimeOffset ExpiresAt;
    }

    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(3);
    private static readonly ConditionalWeakTable<DashboardTabScopes, ProbeCache> Caches = new();

    public static async ValueTask RenderAsync(
        DashboardTabScopes scopes,
        TimeProvider clock,
        DatastarWriter writer,
        DashboardTabScope scope,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        var cache = Caches.GetOrCreateValue(scopes);
        var model = await GetSnapshotAsync(cache, scope.Client, clock, forceRefresh, cancellationToken);
        await DashboardResponses.PatchTabAsync<HealthTab>(writer, DashboardResponses.Parameters((nameof(HealthTab.Model), model)), cancellationToken);
    }

    private static async ValueTask<HealthSnapshot> GetSnapshotAsync(
        ProbeCache cache,
        TerraScaleClient client,
        TimeProvider clock,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        if (!forceRefresh)
        {
            var now = clock.GetUtcNow();
            lock (cache.Gate)
            {
                if (cache.Snapshot is { } cached && now < cache.ExpiresAt)
                {
                    return cached;
                }
            }
        }

        var fresh = await HealthSnapshot.CaptureAsync(client, clock, cancellationToken);
        lock (cache.Gate)
        {
            cache.Snapshot = fresh;
            cache.ExpiresAt = clock.GetUtcNow() + CacheTtl;
        }

        return fresh;
    }
}

public sealed class HealthTabEndpoint(DashboardTabScopes scopes, TimeProvider clock) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/tabs/health");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(
            HttpContext,
            HealthRoutes.Key,
            scope => ValueTask.FromResult(DatastarResults.Stream((writer, ct) => HealthRenderer.RenderAsync(scopes, clock, writer, scope, forceRefresh: true, ct))),
            cancellationToken);
}

public sealed class HealthStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, TimeProvider clock)
    : EndpointWithoutRequest<DatastarResponse>, IWorkspaceFrame
{
    ValueTask IWorkspaceFrame.RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        HealthRenderer.RenderAsync(scopes, clock, writer, scope, forceRefresh: false, cancellationToken);

    public override void Configure()
    {
        Get("/app/_/stream/health");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondStreamAsync(HttpContext, HealthRoutes.Key, scope =>
            ValueTask.FromResult(live.Periodic(
                HealthRoutes.Interval,
                (writer, _, ct) => HealthRenderer.RenderAsync(scopes, clock, writer, scope, forceRefresh: false, ct),
                DashboardUrls.Query(HttpContext, DashboardLiveFeed.RenderedQuery))), cancellationToken);
}
