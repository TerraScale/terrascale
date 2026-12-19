using System.Globalization;
using TerraScale.Dashboard.Pages.Explorer.Models;
using TerraScale.Dashboard.Pages.Explorer.ViewModels;
using TerraScale.Dashboard.Pages.Explorer.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Explorer.Endpoints;

public sealed class ExplorerLiveEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
{
    private const string NoCursor = "from-now";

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
        if (scope.ProjectId is not { Length: > 0 } projectId || !ExplorerRoutes.IsTarget(state) || state.Collection.Length == 0)
        {
            return WorkspaceResponses.Invalid("Choose a project, database and collection to follow live changes.");
        }

        var cursor = HttpContext.Request.Headers["Last-Event-ID"].ToString();
        var lastEventId = cursor is "" or NoCursor ? null : cursor;
        return DatastarResults.Stream(async (writer, cancellationToken) =>
        {
            var opened = await ExplorerLive.SubscribeAsync(scope.Client, projectId, state, lastEventId, cancellationToken);
            await (opened switch
            {
                CollectionSubscription subscription => PumpAsync(writer, subscription, state.FeedId(projectId), cursor == NoCursor, cancellationToken),
                ApiFailure failure => StatusAsync(writer, $"Feed unavailable: {DashboardErrorMapper.Map(failure).Message}", cancellationToken),
            });
        });
    }

    private async ValueTask PumpAsync(DatastarWriter writer, CollectionSubscription subscription, string feedId, bool withoutCursor, CancellationToken cancellationToken)
    {
        await using (subscription)
        {
            if (withoutCursor)
            {
                await writer.PatchSignalsAsync(new { _explorerFeedGap = true }, cancellationToken: cancellationToken);
            }

            await StatusAsync(writer, $"Live · {subscription.Database}.{subscription.Collection}", cancellationToken,
                active: true, eventId: subscription.LastEventId is null ? NoCursor : null);
            var batch = new FeedBatch(writer, feedId, timeProvider, subscription.LastEventId is not null);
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

    private static ValueTask StatusAsync(
        DatastarWriter writer,
        string status,
        CancellationToken cancellationToken,
        bool active = false,
        string? eventId = null,
        bool? hasItems = null)
    {
        var signals = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [ExplorerRoutes.FeedStatusSignal] = status,
            [ExplorerRoutes.FeedIndicatorSignal] = active,
            ["_explorerFeedRetrying"] = false,
        };
        if (hasItems is { } itemsPresent)
        {
            signals["_explorerFeedHasItems"] = itemsPresent;
        }

        return writer.PatchSignalsAsync(DashboardResponses.Signals(signals), false, eventId, cancellationToken);
    }

    private sealed class FeedBatch(DatastarWriter writer, string feedId, TimeProvider timeProvider, bool resuming) : IDatastarBatch
    {
        private readonly List<CollectionChangeEvent> pending = [];
        private readonly DatastarThrottle throttle = new(timeProvider, DatastarThrottle.LiveInterval);
        private int replayWindow = resuming ? ExplorerRoutes.MaxFeedItems : 0;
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

            return $"Live · last {change.EventType}";
        }

        private string Reload(ChangeResync reload)
        {
            pending.Clear();
            replayWindow = 0;
            resync = reload;
            return "Live · feed refreshed";
        }

        public async ValueTask FlushAsync(CancellationToken cancellationToken)
        {
            if (resync is not null)
            {
                await writer.PatchComponentAsync<LiveFeedResync>(
                    DashboardResponses.Parameters(
                        (nameof(LiveFeedResync.FeedId), feedId),
                        (nameof(LiveFeedResync.At), timeProvider.GetUtcNow())),
                    $"#{feedId}",
                    DatastarPatchMode.Replace,
                    cancellationToken);
            }

            if (pending.Count > 0)
            {
                if (replayWindow > 0)
                {
                    var remove = string.Join(',', pending.Select(change => $"#{feedId} > article[data-event-seq='{change.Seq}']"));
                    replayWindow -= pending.Count;
                    await writer.RemoveElementsAsync(remove, cancellationToken);
                }

                await writer.PatchComponentAsync<LiveFeedItems>(
                    DashboardResponses.Parameters((nameof(LiveFeedItems.Changes), pending.ToArray())),
                    $"#{feedId}",
                    DatastarPatchMode.Prepend,
                    cancellationToken);
                var trimScript =
                    $"(() => {{ const root = document.getElementById({DashboardJson.JsString(feedId)}); if (!root) return; "
                    + $"const paused = document.querySelector({DashboardJson.JsString($"#{feedId}-panel [data-feed-pause]")})?.getAttribute('aria-pressed') === 'true'; "
                    + "const articles = [...root.querySelectorAll(':scope > article')]; "
                    + "const targets = paused ? articles.filter(a => a.style.display === 'none') : articles; "
                    + $"for (let i = {ExplorerRoutes.MaxFeedItems.ToString(CultureInfo.InvariantCulture)}; i < targets.length; i++) targets[i].remove(); }})()";
                await writer.ExecuteScriptAsync(trimScript, autoRemove: true, cancellationToken);
            }

            if (status is { } text)
            {
                var eventId = pending.Count > 0 ? pending[^1].EventId : NoCursor;
                bool? hasItems = pending.Count > 0 ? true : resync is not null ? false : null;
                await StatusAsync(writer, text, cancellationToken, active: true, eventId: eventId, hasItems: hasItems);
            }

            pending.Clear();
            resync = null;
            status = null;
            throttle.Flushed();
        }
    }
}
