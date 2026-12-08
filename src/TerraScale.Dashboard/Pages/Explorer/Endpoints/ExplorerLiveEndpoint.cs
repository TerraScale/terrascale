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
            var opened = await ExplorerLive.SubscribeAsync(scope.Client, projectId, state, cancellationToken);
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
            var batch = new FeedBatch(writer, feedId, timeProvider);
            try
            {
                await using var changes = subscription.ReadAllAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
                while (await DatastarHeartbeat.NextAsync(writer, changes, timeProvider, cancellationToken, batch))
                {
                    batch.Add(changes.Current);
                    if (batch.IsDue)
                    {
                        await batch.FlushAsync(cancellationToken);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            await batch.FlushAsync(cancellationToken);
            var reason = subscription.End is { } end ? ExplorerLive.SubscriptionEndReason(end) : "stream ended";
            await StatusAsync(writer, $"Feed closed: {reason}", cancellationToken);
        }
    }

    private static ValueTask StatusAsync(DatastarWriter writer, string status, CancellationToken cancellationToken) =>
        writer.PatchSignalsAsync(
            DashboardResponses.Signals(new Dictionary<string, object?>(StringComparer.Ordinal) { [ExplorerRoutes.FeedStatusSignal] = status }),
            cancellationToken: cancellationToken);

    private sealed class FeedBatch(DatastarWriter writer, string feedId, TimeProvider timeProvider) : IDatastarBatch
    {
        private readonly List<CollectionChangeEvent> pending = [];
        private readonly DatastarThrottle throttle = new(timeProvider, DatastarThrottle.LiveInterval);
        private ChangeResync? resync;
        private string? status;

        public TimeSpan? Due => throttle.Due;

        public bool IsDue => throttle.IsDue;

        public void Add(ChangeStreamEvent item)
        {
            status = item switch
            {
                CollectionChangeEvent change => Append(change),
                ChangeResync reload => Reload(reload),
            };
            throttle.Mark();
        }

        private string Append(CollectionChangeEvent change)
        {
            pending.Add(change);
            if (pending.Count > ExplorerRoutes.MaxFeedItems)
            {
                pending.RemoveAt(0);
            }

            return $"Live · last {change.EventType} at seq {change.Seq}";
        }

        private string Reload(ChangeResync reload)
        {
            pending.Clear();
            resync = reload;
            return $"Live · reloaded after {reload.Reason}";
        }

        public async ValueTask FlushAsync(CancellationToken cancellationToken)
        {
            if (resync is { } reload)
            {
                await writer.PatchComponentAsync<LiveFeedResync>(
                    DashboardResponses.Parameters(
                        (nameof(LiveFeedResync.FeedId), feedId),
                        (nameof(LiveFeedResync.Reason), reload.Reason),
                        (nameof(LiveFeedResync.At), timeProvider.GetUtcNow())),
                    $"#{feedId}",
                    DatastarPatchMode.Replace,
                    cancellationToken);
            }

            if (pending.Count > 0)
            {
                await writer.RemoveElementsAsync($"#{feedId}-empty", cancellationToken);
                await writer.PatchComponentAsync<LiveFeedItems>(
                    DashboardResponses.Parameters((nameof(LiveFeedItems.Changes), pending.ToArray())),
                    $"#{feedId}",
                    DatastarPatchMode.Prepend,
                    cancellationToken);
                await writer.RemoveElementsAsync($"#{feedId} > article:nth-child(n+{ExplorerRoutes.MaxFeedItems + 1})", cancellationToken);
            }

            if (status is { } text)
            {
                await StatusAsync(writer, text, cancellationToken);
            }

            pending.Clear();
            resync = null;
            status = null;
            throttle.Flushed();
        }
    }
}
