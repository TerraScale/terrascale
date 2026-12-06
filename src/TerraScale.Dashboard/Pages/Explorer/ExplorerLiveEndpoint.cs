using TerraScale.Dashboard.Pages.Projects;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Explorer;

public sealed class ExplorerLiveEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
{
    private const int MaxFeedItems = 40;
    public const string StatusSignal = "_explorerFeedStatus";

    private static readonly SubscribeOptions Options = new() { Reconnect = true, MaxReconnectAttempts = 10 };

    public override void Configure()
    {
        Get(ExplorerView.LiveRoute);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var state = ExplorerState.From(WorkspaceView.FromRequest(HttpContext, ExplorerView.Key));
        return scopes.RespondAsync(HttpContext, ExplorerView.Key, scope => ValueTask.FromResult(Open(scope, state)), cancellationToken);
    }

    private DatastarResponse Open(DashboardTabScope scope, ExplorerState state)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId || state.Database.Length == 0 || state.Collection.Length == 0)
        {
            return WorkspaceResponses.Invalid("Choose a project, database and collection to follow live changes.");
        }

        var collection = scope.Client.Database(projectId, state.Database).Collection(state.Collection);
        return DatastarResults.Stream(async (writer, cancellationToken) =>
        {
            var opened = await collection.SubscribeAsync(Options, cancellationToken);
            await (opened switch
            {
                CollectionSubscription subscription => PumpAsync(writer, subscription, cancellationToken),
                ApiFailure failure => StatusAsync(writer, $"Feed unavailable: {DashboardErrorMapper.Map(failure).Message}", cancellationToken),
            });
        });
    }

    private async ValueTask PumpAsync(DatastarWriter writer, CollectionSubscription subscription, CancellationToken cancellationToken)
    {
        await using (subscription)
        {
            await StatusAsync(writer, $"Live · {subscription.Database}.{subscription.Collection}", cancellationToken);
            try
            {
                await using var changes = subscription.ReadAllAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
                while (await DatastarHeartbeat.NextAsync(writer, changes, timeProvider, cancellationToken))
                {
                    var change = changes.Current;
                    await writer.RemoveElementsAsync("#explorer-live-empty", cancellationToken);
                    await writer.PatchComponentAsync<LiveFeedItem>(
                        DashboardResponses.Parameters((nameof(LiveFeedItem.Change), change)),
                        $"#{LiveFeedPanel.FeedId}",
                        DatastarPatchMode.Prepend,
                        cancellationToken);
                    await writer.RemoveElementsAsync($"#{LiveFeedPanel.FeedId} > article:nth-child(n+{MaxFeedItems + 1})", cancellationToken);
                    await StatusAsync(writer, $"Live · last {change.EventType} at seq {change.Seq}", cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var reason = subscription.End is { } end ? Reason(end) : "stream ended";
            await StatusAsync(writer, $"Feed closed: {reason}", cancellationToken);
        }
    }

    private static string Reason(SubscriptionEnd end) => end switch
    {
        SubscriptionClosed closed => closed.Reason,
        ApiFailure failure => DashboardErrorMapper.Map(failure).Message,
    };

    private static ValueTask StatusAsync(DatastarWriter writer, string status, CancellationToken cancellationToken) =>
        writer.PatchSignalsAsync(
            DashboardResponses.Signals(new Dictionary<string, object?>(StringComparer.Ordinal) { [StatusSignal] = status }),
            cancellationToken: cancellationToken);
}
