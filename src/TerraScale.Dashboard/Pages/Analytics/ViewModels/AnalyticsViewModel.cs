using TerraScale.Dashboard.Pages.Analytics.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Analytics.ViewModels;

public sealed class AnalyticsDatabaseList
{
    public IReadOnlyList<DatabaseInfo>? Databases { get; set; }
}

public sealed class AnalyticsViewModel(TimeProvider timeProvider)
{
    public async ValueTask<AnalyticsTabModel> LoadAsync(
        TerraScaleClient sdk,
        string projectId,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        AnalyticsDatabaseList? known,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(view);
        var range = AnalyticsRoutes.RangeOf(view);
        var database = AnalyticsRoutes.DatabaseOf(view);
        var analyticsRange = new AnalyticsRange(range);
        var reuse = known?.Databases is { } cached && trigger is { Kind: DashboardLiveKinds.MetricsFlushed } ? cached : null;
        var databasesTask = reuse is null ? PagedListing.DatabasesAsync(sdk, projectId, cancellationToken) : null;
        var analyticsTask = sdk.Analytics.GetAnalyticsAsync(projectId, analyticsRange, database, cancellationToken);
        if (databasesTask is not null)
        {
            await Task.WhenAll(databasesTask, analyticsTask);
        }

        var (analytics, analyticsError) = AnalyticsOf(await analyticsTask);
        var (databases, databasesError) = databasesTask is null ? (reuse!, null) : DatabasesOf(await databasesTask);
        var (summary, summaryError) = analytics is null && database is null
            ? SummaryOf(await sdk.Analytics.GetMetricsSummaryAsync(projectId, analyticsRange, cancellationToken))
            : (null, null);
        if (known is not null && databasesError is null)
        {
            known.Databases = databases;
        }

        return new AnalyticsTabModel(
            projectId,
            range,
            database,
            AnalyticsRoutes.SortOf(view),
            databases,
            analytics,
            analyticsError,
            summary,
            summaryError,
            databasesError,
            ConsoleActions.LiveLabel(trigger, timeProvider.GetUtcNow()));
    }

    private static (IReadOnlyList<DatabaseInfo> Databases, DashboardError? Error) DatabasesOf(PagedListingOutcome<DatabaseInfo> outcome) => outcome switch
    {
        IReadOnlyList<DatabaseInfo> items => ([.. items.OrderBy(static database => database.Name, StringComparer.Ordinal)], null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure) with { Title = "Databases unavailable" }),
    };

    private static (ProjectAnalytics? Analytics, DashboardError? Error) AnalyticsOf(GetAnalyticsOutcome outcome) => outcome switch
    {
        ProjectAnalytics analytics => (analytics, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure)),
    };

    private static (MetricsSummary? Summary, DashboardError? Error) SummaryOf(GetMetricsSummaryOutcome outcome) => outcome switch
    {
        MetricsSummary summary => (summary, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure)),
    };
}
