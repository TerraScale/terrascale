using TerraScale.Dashboard.Pages.Explorer.Models;
using TerraScale.Dashboard.Pages.Explorer.ViewModels;
using TerraScale.Dashboard.Pages.Explorer.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Explorer.Endpoints;

public sealed class ExplorerLiveEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get(ExplorerRoutes.LiveRoute);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var state = ExplorerState.From(WorkspaceView.FromRequest(HttpContext, ExplorerRoutes.Key));
        return scopes.RespondAsync(HttpContext, ExplorerRoutes.Key, scope => ValueTask.FromResult(Open(scope, state)), cancellationToken);
    }

    private DatastarResponse Open(DashboardTabScope scope, ExplorerState state)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId || state.Database.Length == 0 || state.Collection.Length == 0)
        {
            return WorkspaceResponses.Invalid("Choose a project, database and collection to follow live changes.");
        }

        return DatastarResults.Stream(async (writer, cancellationToken) =>
        {
            var opened = await ExplorerViewModel.SubscribeAsync(scope.Client, projectId, state, cancellationToken);
            await (opened switch
            {
                CollectionSubscription subscription => PumpAsync(writer, subscription, state.FeedId, cancellationToken),
                ApiFailure failure => StatusAsync(writer, $"Feed unavailable: {DashboardErrorMapper.Map(failure).Message}", cancellationToken),
            });
        });
    }

    private async ValueTask PumpAsync(DatastarWriter writer, CollectionSubscription subscription, string feedId, CancellationToken cancellationToken)
    {
        await using (subscription)
        {
            await StatusAsync(writer, $"Live · {subscription.Database}.{subscription.Collection}", cancellationToken);
            try
            {
                await using var changes = subscription.ReadAllAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
                while (await DatastarHeartbeat.NextAsync(writer, changes, timeProvider, cancellationToken))
                {
                    await RenderAsync(writer, changes.Current, feedId, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var reason = subscription.End is { } end ? ExplorerViewModel.SubscriptionEndReason(end) : "stream ended";
            await StatusAsync(writer, $"Feed closed: {reason}", cancellationToken);
        }
    }

    private ValueTask RenderAsync(DatastarWriter writer, ChangeStreamEvent item, string feedId, CancellationToken cancellationToken) => item switch
    {
        CollectionChangeEvent change => AppendAsync(writer, change, feedId, cancellationToken),
        ChangeResync resync => ReloadAsync(writer, resync, feedId, cancellationToken),
    };

    private async ValueTask ReloadAsync(DatastarWriter writer, ChangeResync resync, string feedId, CancellationToken cancellationToken)
    {
        await writer.PatchComponentAsync<LiveFeedResync>(
            DashboardResponses.Parameters(
                (nameof(LiveFeedResync.Reason), resync.Reason),
                (nameof(LiveFeedResync.At), timeProvider.GetUtcNow())),
            $"#{feedId}",
            DatastarPatchMode.Inner,
            cancellationToken);
        await StatusAsync(writer, $"Live · reloaded after {resync.Reason}", cancellationToken);
    }

    private static async ValueTask AppendAsync(DatastarWriter writer, CollectionChangeEvent change, string feedId, CancellationToken cancellationToken)
    {
        await writer.RemoveElementsAsync($"#{feedId}-empty", cancellationToken);
        await writer.PatchComponentAsync<LiveFeedItem>(
            DashboardResponses.Parameters((nameof(LiveFeedItem.Change), change)),
            $"#{feedId}",
            DatastarPatchMode.Prepend,
            cancellationToken);
        await writer.RemoveElementsAsync($"#{feedId} > article:nth-child(n+{ExplorerRoutes.MaxFeedItems + 1})", cancellationToken);
        await StatusAsync(writer, $"Live · last {change.EventType} at seq {change.Seq}", cancellationToken);
    }

    private static ValueTask StatusAsync(DatastarWriter writer, string status, CancellationToken cancellationToken) =>
        writer.PatchSignalsAsync(
            DashboardResponses.Signals(new Dictionary<string, object?>(StringComparer.Ordinal) { [ExplorerRoutes.FeedStatusSignal] = status }),
            cancellationToken: cancellationToken);
}
