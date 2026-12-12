using TerraScale.Dashboard.Pages.Explorer.Models;

namespace TerraScale.Dashboard.Pages.Explorer.ViewModels;

public static class ExplorerLive
{
    private static readonly SubscribeOptions SubscribeOptions = new() { Reconnect = true, MaxReconnectAttempts = 10 };

    private static readonly LiveSessionOptions LiveOptions = new() { MaxReconnectAttempts = 8 };

    public static Task<SubscribeCollectionOutcome> SubscribeAsync(
        TerraScaleClient sdk,
        string projectId,
        ExplorerState state,
        string? lastEventId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(state);
        return sdk.Database(projectId, state.Database).Collection(state.Collection).SubscribeAsync(SubscribeOptions with { LastEventId = lastEventId }, cancellationToken);
    }

    public static string SubscriptionEndReason(SubscriptionEnd end) => end switch
    {
        SubscriptionClosed => "Reload to reconnect.",
        ApiFailure failure => DashboardErrorMapper.Map(failure).Message,
    };

    public static LiveClient OpenSession(DatabaseClient database)
    {
        ArgumentNullException.ThrowIfNull(database);
        return database.Live(LiveOptions);
    }

    public static LiveQuery OpenQuery(LiveClient session, ExplorerState state, CollectionDefinition? definition)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(state);
        var spec = ExplorerQuery.Spec(state with { Offset = 0 }, definition);
        return state.IsSearch
            ? session.Search(ExplorerRoutes.LiveQueryName, state.Collection, ExplorerQuery.Search(state, spec))
            : session.Query(ExplorerRoutes.LiveQueryName, state.Collection, builder => ExplorerQuery.Apply(builder, spec));
    }
}
