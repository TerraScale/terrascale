using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Shell;

public static class TabPendingParameters
{
    public static IReadOnlyDictionary<string, object?> For(DashboardTabScope scope, DateTimeOffset renderedAt, DashboardLiveEvent? trigger)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return DashboardResponses.Parameters(
            (nameof(TabPending.Tab), scope.Tab),
            (nameof(TabPending.ProjectId), scope.ProjectId),
            (nameof(TabPending.RenderedAt), renderedAt),
            (nameof(TabPending.LastEvent), trigger));
    }
}
